using System.Net;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.Embeddings;
using LLamaServerClient.Server;

namespace UnitTests;

public sealed partial class EmbeddingModelTests
{
    [TestMethod]
    public async Task TextAndMediaBatchPreservesNativeShapesAndNestedResults()
    {
        using Context context = new();
        byte[] firstImage = [0, 1, 255];
        byte[] secondImage = [2, 3];
        EmbeddingRequest request = new([
            EmbeddingContent.Text("first"),
            EmbeddingContent.FromParts(EmbeddingPart.Text("before "), EmbeddingPart.Image(firstImage),
                EmbeddingPart.Text(" between "), EmbeddingPart.Image(secondImage)),
            EmbeddingContent.FromParts(EmbeddingPart.Image(secondImage))
        ]);
        context.Respond = (_, _) => Task.FromResult(Json("""
                                                         [{"index":2,"embedding":[[5,6]]},{"index":0,"embedding":[[1,2]]},
                                                          {"index":1,"embedding":[[3,4],[7,8]]}]
                                                         """));

        EmbeddingResponse response = await context.Model.EmbedAsync(request).WaitAsync(Watchdog);

        CollectionAssert.AreEquivalent(new[] { "model", "content" },
            context.Payload.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual(context.Model.Id, context.Payload.GetProperty("model").GetString());
        JsonElement contents = context.Payload.GetProperty("content");
        Assert.AreEqual(3, contents.GetArrayLength());
        Assert.AreEqual("first", contents[0].GetString());
        CollectionAssert.AreEquivalent(new[] { "prompt_string", "multimodal_data" },
            contents[1].EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual("before <media> between <media>", contents[1].GetProperty("prompt_string").GetString());
        JsonElement media = contents[1].GetProperty("multimodal_data");
        Assert.AreEqual(2, media.GetArrayLength());
        CollectionAssert.AreEqual(firstImage, Convert.FromBase64String(media[0].GetString()!));
        CollectionAssert.AreEqual(secondImage, Convert.FromBase64String(media[1].GetString()!));
        Assert.AreEqual("<media>", contents[2].GetProperty("prompt_string").GetString());
        CollectionAssert.AreEqual(secondImage,
            Convert.FromBase64String(contents[2].GetProperty("multimodal_data")[0].GetString()!));
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, response.Results.Select(result => result.Index).ToArray());
        CollectionAssert.AreEqual(new[] { 1, 2, 1 }, response.Results.Select(result => result.Vectors.Count).ToArray());
        CollectionAssert.AreEqual(new float[] { 1, 2 }, response.Results[0].Vectors[0].ToArray());
        CollectionAssert.AreEqual(new float[] { 3, 4 }, response.Results[1].Vectors[0].ToArray());
        CollectionAssert.AreEqual(new float[] { 7, 8 }, response.Results[1].Vectors[1].ToArray());
        CollectionAssert.AreEqual(new float[] { 5, 6 }, response.Results[2].Vectors[0].ToArray());
        Assert.AreEqual(1, context.RequestCount);
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(int.MaxValue)]
    public async Task RequestNormalizationReachesHttpUnchanged(int normalization)
    {
        using Context context = new();
        EmbeddingRequest request = new([EmbeddingContent.Text("text")]) { Normalization = normalization };

        await context.Model.EmbedAsync(request).WaitAsync(Watchdog);

        CollectionAssert.AreEquivalent(new[] { "model", "content", "embd_normalize" },
            context.Payload.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual(normalization, context.Payload.GetProperty("embd_normalize").GetInt32());
    }

    [TestMethod]
    public async Task HttpResponsesRemainIndependentReadOnlySnapshotsAcrossRequests()
    {
        using Context context = new();
        EmbeddingResponse first = await context.Model.EmbedAsync("first").WaitAsync(Watchdog);
        context.Respond = (_, _) => Task.FromResult(Json("""[{"index":0,"embedding":[[3,4,5],[6,7,8]]}]"""));

        EmbeddingResponse second = await context.Model.EmbedAsync("second").WaitAsync(Watchdog);

        Assert.AreNotSame(first, second);
        Assert.AreNotSame(first.Results[0], second.Results[0]);
        CollectionAssert.AreEqual(new float[] { 1.25f, -2.5f, 0 }, first.Results[0].Vectors[0].ToArray());
        Assert.AreEqual(1, first.Results[0].Vectors.Count);
        Assert.AreEqual(2, second.Results[0].Vectors.Count);
        Assert.ThrowsExactly<NotSupportedException>(() => ((IList<EmbeddingResult>)first.Results).Clear());
        Assert.ThrowsExactly<NotSupportedException>(() => ((IList<ReadOnlyMemory<float>>)first.Results[0].Vectors).Clear());
    }

    [TestMethod]
    public async Task ExplicitLoadWaitsForEventPropertyRefreshBeforeQueuedEmbedding()
    {
        using ControlledEventStream events = new();
        TaskCompletionSource loadStarted = NewSignal();
        TaskCompletionSource propertiesStarted = NewSignal();
        TaskCompletionSource<HttpResponseMessage> properties = NewCompletion<HttpResponseMessage>();
        JsonElement payload = default;
        int embeddingRequests = 0;
        using HttpClient httpClient = new(new TestHttpMessageHandler(async (request, token) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/props" when request.RequestUri.Query.Length == 0: return Json("{\"role\":\"router\"}");
                case "/props":
                    propertiesStarted.TrySetResult();
                    return await properties.Task.WaitAsync(token);
                case "/models":
                    return Json("""
                                {"data":[{"id":"test-embedding","status":{"value":"unloaded","args":["--embedding"]}}]}
                                """);
                case "/models/sse": return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(events) };
                case "/models/load":
                    loadStarted.SetResult();
                    return Json("{\"success\":true}");
                case "/embedding":
                    payload = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
                    Interlocked.Increment(ref embeddingRequests);
                    return Json(SingleResponse);
                default: throw new AssertFailedException($"Unexpected request: {request.RequestUri}");
            }
        }));
        await using LLamaServer server = await LLamaServer.ConnectAsync(new Uri("http://localhost/"), httClient: httpClient);
        await events.ReadStarted.Task.WaitAsync(Watchdog);
        EmbeddingModel model = (EmbeddingModel)server.Models[0];
        EmbeddingRequest request = new([
            EmbeddingContent.FromParts(EmbeddingPart.Text("before "), EmbeddingPart.Image(new byte[] { 1 }))
        ]);

        Task load = model.LoadAsync();
        await loadStarted.Task.WaitAsync(Watchdog);
        Task<EmbeddingResponse> embedding = model.EmbedAsync(request);
        events.Lifecycle(model.Id, "loaded");
        await propertiesStarted.Task.WaitAsync(Watchdog);
        Assert.IsFalse(load.IsCompleted);
        Assert.IsFalse(embedding.IsCompleted);
        Assert.IsFalse(model.PropertiesInitialized);
        Assert.AreEqual(0, Volatile.Read(ref embeddingRequests));
        properties.SetResult(Json("""{"media_marker":"[current]","modalities":{"vision":true}}"""));

        await Task.WhenAll(load, embedding).WaitAsync(Watchdog);

        Assert.AreEqual(ModelStatus.Loaded, model.Status);
        Assert.AreEqual(model.Id, payload.GetProperty("model").GetString());
        Assert.AreEqual("before [current]", payload.GetProperty("content").GetProperty("prompt_string").GetString());
        Assert.AreEqual(1, embedding.Result.Results.Count);
        Assert.AreEqual(1, Volatile.Read(ref embeddingRequests));
        await model.EmbedAsync("next").WaitAsync(Watchdog);
        Assert.AreEqual(2, Volatile.Read(ref embeddingRequests));
    }
}