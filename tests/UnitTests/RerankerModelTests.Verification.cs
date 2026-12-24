using System.Net;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.Reranking;
using LLamaServerClient.Server;

namespace UnitTests;

public sealed partial class RerankerModelTests
{
    [TestMethod]
    public async Task ExplicitLoadWaitsForEventPropertyRefreshBeforeQueuedReranking()
    {
        using ControlledEventStream events = new();
        TaskCompletionSource loadStarted = NewSignal();
        TaskCompletionSource propertiesStarted = NewSignal();
        TaskCompletionSource<HttpResponseMessage> properties = NewCompletion<HttpResponseMessage>();
        JsonElement payload = default;
        int rerankingRequests = 0;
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
                                {"data":[{"id":"test-reranker","status":{"value":"unloaded","args":["--reranking"]}}]}
                                """);
                case "/models/sse": return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(events) };
                case "/models/load":
                    loadStarted.SetResult();
                    return Json("{\"success\":true}");
                case "/reranking":
                    payload = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
                    Interlocked.Increment(ref rerankingRequests);
                    return Json(SingleResponse);
                default: throw new AssertFailedException($"Unexpected request: {request.RequestUri}");
            }
        }));
        await using LLamaServer server = await LLamaServer.ConnectAsync(new Uri("http://localhost/"), httClient: httpClient);
        await events.ReadStarted.Task.WaitAsync(Watchdog);
        RerankerModel model = (RerankerModel)server.Models[0];
        RerankingRequest request = new(RerankingContent.Text("before <media>"),
            [RerankingContent.Image(new byte[] { 1 })]);

        Task load = model.LoadAsync();
        await loadStarted.Task.WaitAsync(Watchdog);
        Task<RerankingResponse> reranking = model.RerankAsync(request);
        events.Lifecycle(model.Id, "loaded");
        await propertiesStarted.Task.WaitAsync(Watchdog);
        Assert.IsFalse(load.IsCompleted);
        Assert.IsFalse(reranking.IsCompleted);
        Assert.IsFalse(model.PropertiesInitialized);
        Assert.AreEqual(0, Volatile.Read(ref rerankingRequests));
        properties.SetResult(Json("""{"media_marker":"[current]","modalities":{"vision":true}}"""));

        await Task.WhenAll(load, reranking).WaitAsync(Watchdog);

        Assert.AreEqual(ModelStatus.Loaded, model.Status);
        Assert.AreEqual(model.Id, payload.GetProperty("model").GetString());
        Assert.AreEqual("before <media>", payload.GetProperty("query").GetString());
        Assert.AreEqual("AQ==", payload.GetProperty("documents")[0].GetProperty("image")[0].GetString());
        Assert.AreEqual(1, reranking.Result.Results.Count);
        Assert.AreEqual(1, Volatile.Read(ref rerankingRequests));
        await model.RerankAsync("query", "next").WaitAsync(Watchdog);
        Assert.AreEqual(2, Volatile.Read(ref rerankingRequests));
    }
}