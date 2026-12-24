using System.Net;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.DTO;
using LLamaServerClient.Reranking;
using LLamaServerClient.Transport;

namespace UnitTests;

[TestClass]
public sealed partial class RerankerModelTests
{
    private const string SingleResponse = """
                                          {"model":"server-model","object":"list","usage":{"prompt_tokens":7,"total_tokens":12},
                                           "results":[{"index":0,"relevance_score":0.95}]}
                                          """;

    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TextOverloadsSendAuthenticatedNativeRequests(bool collection)
    {
        using Context context = new("org/model&model=other#fragment+%2F");
        RerankingResponse response = collection
            ? await context.Model.RerankAsync(" query\n", new[] { " document\t" }).WaitAsync(Watchdog)
            : await context.Model.RerankAsync(" query\n", " document\t").WaitAsync(Watchdog);

        CollectionAssert.AreEquivalent(new[] { "model", "query", "documents" },
            context.Payload.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual(" query\n", context.Payload.GetProperty("query").GetString());
        Assert.AreEqual(" document\t", context.Payload.GetProperty("documents")[0].GetString());
        Assert.AreEqual(1, context.Payload.GetProperty("documents").GetArrayLength());
        Assert.AreEqual(context.Model.Id, context.Payload.GetProperty("model").GetString());
        Assert.AreEqual(1, context.RequestCount);
        Assert.AreEqual("server-model", response.Model);
        Assert.AreEqual(0, response.Results[0].Index);
        Assert.AreEqual(0.95, response.Results[0].RelevanceScore);
    }

    [TestMethod]
    public async Task TextBatchPreservesDocumentOrderAndServerRanking()
    {
        using Context context = new();
        context.Respond = (_, _) => Task.FromResult(Json("""
                                                         {"model":"server-model","object":"list","usage":{"prompt_tokens":12,"total_tokens":7},
                                                          "results":[{"index":1,"relevance_score":1.5},{"index":0,"relevance_score":-2.5}]}
                                                         """));

        RerankingResponse response = await context.Model.RerankAsync("query", new[] { " first\t", "\nsecond " }).WaitAsync(Watchdog);

        CollectionAssert.AreEqual(new[] { " first\t", "\nsecond " },
            context.Payload.GetProperty("documents").EnumerateArray().Select(value => value.GetString()).ToArray());
        CollectionAssert.AreEqual(new[] { 1, 0 }, response.Results.Select(result => result.Index).ToArray());
        CollectionAssert.AreEqual(new[] { 1.5, -2.5 }, response.Results.Select(result => result.RelevanceScore).ToArray());
        Assert.AreEqual(12, response.Usage.PromptTokens);
        Assert.AreEqual(7, response.Usage.TotalTokens);
    }

    [TestMethod]
    public async Task MixedRequestSendsImagesWithoutConstructingPromptsOrTruncatingText()
    {
        using Context context = new();
        string text = " before\n" + new string('x', 8192);
        byte[] firstImage = [0, 1, 255];
        byte[] secondImage = [2, 3];
        RerankingRequest request = new(
            RerankingContent.FromImages([firstImage, secondImage], text), [
                RerankingContent.Text(" first\t"),
                RerankingContent.Image(secondImage),
                RerankingContent.FromImages([secondImage, firstImage], " last\n")
            ]) { TopN = 1 };
        context.Respond = (_, _) => Task.FromResult(Json("""
                                                         {"model":"server-model","object":"list","usage":{"prompt_tokens":100,"total_tokens":101},
                                                          "results":[{"index":2,"relevance_score":-3.5}]}
                                                         """));

        RerankingResponse response = await context.Model.RerankAsync(request).WaitAsync(Watchdog);

        CollectionAssert.AreEquivalent(new[] { "model", "query", "documents", "top_n" },
            context.Payload.EnumerateObject().Select(property => property.Name).ToArray());
        JsonElement query = context.Payload.GetProperty("query");
        CollectionAssert.AreEquivalent(new[] { "text", "image" }, query.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual(text, query.GetProperty("text").GetString());
        CollectionAssert.AreEqual(new[] { "AAH/", "AgM=" },
            query.GetProperty("image").EnumerateArray().Select(value => value.GetString()).ToArray());
        JsonElement documents = context.Payload.GetProperty("documents");
        Assert.AreEqual(3, documents.GetArrayLength());
        Assert.AreEqual(" first\t", documents[0].GetString());
        CollectionAssert.AreEquivalent(new[] { "image" }, documents[1].EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual("AgM=", documents[1].GetProperty("image")[0].GetString());
        Assert.AreEqual(" last\n", documents[2].GetProperty("text").GetString());
        CollectionAssert.AreEqual(new[] { "AgM=", "AAH/" },
            documents[2].GetProperty("image").EnumerateArray().Select(value => value.GetString()).ToArray());
        Assert.AreEqual(1, context.Payload.GetProperty("top_n").GetInt32());
        Assert.AreEqual(2, response.Results[0].Index);
        Assert.AreEqual(100, response.Usage.PromptTokens);
        Assert.AreEqual(ModelStatus.Loaded, context.Model.Status);
    }

    [TestMethod]
    [DataRow(ModelStatus.Unknown)]
    [DataRow(ModelStatus.Unloaded)]
    [DataRow(ModelStatus.Loading)]
    [DataRow(ModelStatus.Downloading)]
    [DataRow(ModelStatus.Incomplete)]
    [DataRow(ModelStatus.Loaded)]
    [DataRow(ModelStatus.Sleeping)]
    public async Task RequestsRequirePropertiesForCurrentResidency(ModelStatus status)
    {
        using Context context = new();
        context.Model.SetModelStatus(ModelStatus.Unloaded);
        context.Model.SetModelStatus(status);

        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => context.Model.RerankAsync("query", "document").WaitAsync(Watchdog));

        StringAssert.Contains(error.Message, context.Model.Id);
        Assert.AreEqual(status, context.Model.Status);
        Assert.AreEqual(0, context.RequestCount);
        context.Model.InitializeModelProperties(new ModelPropsDto());
        await context.Model.RerankAsync("query", "document").WaitAsync(Watchdog);
        Assert.AreEqual(1, context.RequestCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UnsupportedImagesTakePrecedenceOverMarkerValidation(bool queryImage)
    {
        using Context context = new();
        context.Model.InitializeModelProperties(new ModelPropsDto());
        RerankingContent image = RerankingContent.Image(new byte[] { 1 }, "<media>");
        RerankingRequest request = new(queryImage ? image : RerankingContent.Text("<media>"),
            [RerankingContent.Text("first"), queryImage ? RerankingContent.Text("document") : image]);

        NotSupportedException error = await Assert.ThrowsExactlyAsync<NotSupportedException>(() => context.Model.RerankAsync(request).WaitAsync(Watchdog));

        StringAssert.Contains(error.Message, "Image");
        Assert.AreEqual(0, context.RequestCount);
        context.Model.InitializeModelProperties(new ModelPropsDto { MediaMarker = "<media>" });
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => context.Model.RerankAsync(request).WaitAsync(Watchdog));
        Assert.AreEqual(0, context.RequestCount);
        await context.Model.RerankAsync("query", "document").WaitAsync(Watchdog);
        Assert.AreEqual(1, context.RequestCount);
    }

    [TestMethod]
    public async Task UnsupportedTextInLaterDocumentTakesPrecedenceOverMarkerValidation()
    {
        using Context context = new();
        context.Model.InitializeModelProperties(new ModelPropsDto { Modalities = new ModalitiesDto { Vision = true } });
        context.Model.UpdateModelInfo(new ModelDto
        {
            Id = context.Model.Id, Architecture = new ModelArchitectureDto { InputModalities = ["image"] }
        });
        RerankingRequest request = new(RerankingContent.Image(new byte[] { 1 }), [
            RerankingContent.Image(new byte[] { 2 }), RerankingContent.Text("<media>")
        ]);

        NotSupportedException error = await Assert.ThrowsExactlyAsync<NotSupportedException>(() => context.Model.RerankAsync(request).WaitAsync(Watchdog));

        StringAssert.Contains(error.Message, "Text");
        Assert.AreEqual(0, context.RequestCount);
    }

    [TestMethod]
    [DataRow(null, false)]
    [DataRow("", false)]
    [DataRow(" ", false)]
    [DataRow("caption", false)]
    [DataRow(null, true)]
    [DataRow("", true)]
    [DataRow(" ", true)]
    [DataRow("caption", true)]
    public async Task ImageOnlyModelsRequireTextSupportOnlyForNonemptyText(string? text, bool queryText)
    {
        using Context context = new();
        context.Model.UpdateModelInfo(new ModelDto
        {
            Id = context.Model.Id, Architecture = new ModelArchitectureDto { InputModalities = ["image"] }
        });
        RerankingRequest request = new(RerankingContent.Image(new byte[] { 1 }, queryText ? text : null),
            [RerankingContent.Image(new byte[] { 2 }, queryText ? null : text)]);

        if (string.IsNullOrEmpty(text))
        {
            await context.Model.RerankAsync(request).WaitAsync(Watchdog);
            Assert.AreEqual(1, context.RequestCount);
        }
        else
        {
            NotSupportedException error = await Assert.ThrowsExactlyAsync<NotSupportedException>(() => context.Model.RerankAsync(request).WaitAsync(Watchdog));
            StringAssert.Contains(error.Message, "Text");
            Assert.AreEqual(0, context.RequestCount);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ImagesRequireNonemptyMarkerAndValidationReleasesSemaphore(bool queryImage)
    {
        using Context context = new();
        context.Model.InitializeModelProperties(new ModelPropsDto { Modalities = new ModalitiesDto { Vision = true } });
        RerankingContent image = RerankingContent.Image(new byte[] { 1 });
        RerankingRequest request = new(queryImage ? image : RerankingContent.Text("query"),
            [queryImage ? RerankingContent.Text("document") : image]) { TopN = 0 };

        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => context.Model.RerankAsync(request).WaitAsync(Watchdog));

        StringAssert.Contains(error.Message, "nonempty media marker");
        Assert.AreEqual(0, context.RequestCount);
        await context.Model.RerankAsync("query", "document").WaitAsync(Watchdog);
        Assert.AreEqual(1, context.RequestCount);
    }

    [TestMethod]
    [DataRow(false, true, false)]
    [DataRow(false, true, true)]
    [DataRow(true, false, false)]
    [DataRow(true, false, true)]
    [DataRow(true, true, false)]
    [DataRow(true, true, true)]
    public async Task ImageBearingPairsRejectMarkerOnEitherSide(bool queryImage, bool documentImage, bool queryMarker)
    {
        using Context context = new();
        string queryText = queryMarker ? "before<media>after" : "query";
        string documentText = queryMarker ? "document" : "before<media>after";
        RerankingRequest request = new(
            queryImage ? RerankingContent.Image(new byte[] { 1 }, queryText) : RerankingContent.Text(queryText), [
                RerankingContent.Text("first"),
                documentImage ? RerankingContent.Image(new byte[] { 2 }, documentText) : RerankingContent.Text(documentText)
            ]) { TopN = 0 };

        ArgumentException error = await Assert.ThrowsExactlyAsync<ArgumentException>(() => context.Model.RerankAsync(request).WaitAsync(Watchdog));

        Assert.AreEqual("request", error.ParamName);
        StringAssert.Contains(error.Message, "current media marker");
        Assert.AreEqual(0, context.RequestCount);
        await context.Model.RerankAsync("query", "document").WaitAsync(Watchdog);
        Assert.AreEqual(1, context.RequestCount);
    }

    [TestMethod]
    public async Task TextOnlyPairAllowsMarkerWhenAnotherDocumentContainsImages()
    {
        using Context context = new();
        RerankingRequest request = new(RerankingContent.Text("query"), [
            RerankingContent.Text("before<media>after"), RerankingContent.Image(new byte[] { 1 }, "<MEDIA>")
        ]) { TopN = 1 };

        await context.Model.RerankAsync(request).WaitAsync(Watchdog);

        Assert.AreEqual("before<media>after", context.Payload.GetProperty("documents")[0].GetString());
        Assert.AreEqual("<MEDIA>", context.Payload.GetProperty("documents")[1].GetProperty("text").GetString());
        Assert.AreEqual(1, context.RequestCount);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("<media>")]
    public async Task TextOnlyRequestsAllowLiteralMarkerAndDoNotRequireMarker(string marker)
    {
        using Context context = new();
        context.Model.InitializeModelProperties(new ModelPropsDto { MediaMarker = marker });

        await context.Model.RerankAsync("query<media>", "document<media>").WaitAsync(Watchdog);

        Assert.AreEqual("query<media>", context.Payload.GetProperty("query").GetString());
        Assert.AreEqual("document<media>", context.Payload.GetProperty("documents")[0].GetString());
    }

    [TestMethod]
    [DataRow("{\"error\":{\"code\":123,\"message\":\"server detail\"}}")]
    [DataRow("{")]
    [DataRow("")]
    public async Task HttpErrorsPreserveStatusAndAvailableServerDetailsAndReleaseSemaphore(string body)
    {
        using Context context = new();
        context.Respond = (_, _) => Task.FromResult(Json(body, HttpStatusCode.ServiceUnavailable));

        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => context.Model.RerankAsync("query", "document").WaitAsync(Watchdog));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        if (body.Contains("server detail"))
        {
            StringAssert.Contains(error.Message, "123");
            StringAssert.Contains(error.Message, "server detail");
        }

        context.Respond = (_, _) => Task.FromResult(Json(SingleResponse));
        await context.Model.RerankAsync("query", "next").WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    [DataRow("http")]
    [DataRow("io")]
    public async Task TransportFailuresPropagateUnchangedAndReleaseSemaphore(string kind)
    {
        using Context context = new();
        Exception original = kind == "http" ? new HttpRequestException("transport failure") : new IOException("transport failure");
        context.Respond = (_, _) => Task.FromException<HttpResponseMessage>(original);

        Assert.AreSame(original, await CaptureFailureAsync(context.Model.RerankAsync("query", "document")));

        context.Respond = (_, _) => Task.FromResult(Json(SingleResponse));
        await context.Model.RerankAsync("query", "next").WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    public async Task HttpResponsesRemainIndependentReadOnlySnapshotsAcrossRequests()
    {
        using Context context = new();
        RerankingResponse first = await context.Model.RerankAsync("query", "first").WaitAsync(Watchdog);
        context.Respond = (_, _) => Task.FromResult(Json("""
                                                         {"model":"second-model","object":"list","usage":{"prompt_tokens":3,"total_tokens":4},
                                                          "results":[{"index":0,"relevance_score":-2.5}]}
                                                         """));

        RerankingResponse second = await context.Model.RerankAsync("query", "second").WaitAsync(Watchdog);

        Assert.AreNotSame(first, second);
        Assert.AreNotSame(first.Usage, second.Usage);
        Assert.AreNotSame(first.Results, second.Results);
        Assert.AreNotSame(first.Results[0], second.Results[0]);
        Assert.AreEqual("server-model", first.Model);
        Assert.AreEqual(7, first.Usage.PromptTokens);
        Assert.AreEqual(12, first.Usage.TotalTokens);
        Assert.AreEqual(0.95, first.Results[0].RelevanceScore);
        Assert.AreEqual("second-model", second.Model);
        Assert.AreEqual(3, second.Usage.PromptTokens);
        Assert.AreEqual(4, second.Usage.TotalTokens);
        Assert.AreEqual(-2.5, second.Results[0].RelevanceScore);
        Assert.ThrowsExactly<NotSupportedException>(() => ((IList<RerankingResult>)first.Results).Clear());
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body) };

    private static TaskCompletionSource<T> NewCompletion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Context : IDisposable
    {
        private readonly RestClient client;
        private readonly CancellationTokenSource lifetime = new(Watchdog);
        private int requestCount;

        public Context(string id = "test-model")
        {
            this.HttpClient = new HttpClient(new TestHttpMessageHandler(async (request, token) =>
            {
                Assert.AreEqual(HttpMethod.Post, request.Method);
                Assert.AreEqual("Bearer", request.Headers.Authorization?.Scheme);
                Assert.AreEqual("test-key", request.Headers.Authorization?.Parameter);
                Assert.AreEqual("", request.RequestUri!.Query);
                Assert.AreEqual("", request.RequestUri.Fragment);
                Assert.IsTrue(request.RequestUri.AbsolutePath is "/api/reranking" or "/api/models/load" or "/api/models/unload");
                this.Payload = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
                Interlocked.Increment(ref this.requestCount);
                return await this.Respond(request.RequestUri.AbsolutePath, token);
            }));
            this.client = new RestClient(new Uri("http://localhost/api/"), "test-key", this.HttpClient);
            this.Model = new RerankerModel(id, this.client, this.lifetime.Token);
            this.Model.InitializeModelProperties(new ModelPropsDto
            {
                MediaMarker = "<media>", Modalities = new ModalitiesDto { Vision = true }
            });
        }

        public RerankerModel Model { get; }
        public HttpClient HttpClient { get; }
        public JsonElement Payload { get; private set; }
        public int RequestCount => Volatile.Read(ref this.requestCount);

        public Func<string, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; }
            = (path, _) => Task.FromResult(Json(path == "/api/reranking" ? SingleResponse : "{\"success\":true}"));

        public void Dispose()
        {
            this.lifetime.Cancel();
            this.lifetime.Dispose();
            this.client.Dispose();
            this.HttpClient.Dispose();
        }

        public void CancelLifetime() => this.lifetime.Cancel();
    }
}