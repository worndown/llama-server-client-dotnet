using System.Net;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.DTO;
using LLamaServerClient.Embeddings;
using LLamaServerClient.Transport;

namespace UnitTests;

[TestClass]
public sealed partial class EmbeddingModelTests
{
    private const string SingleResponse = """[{"index":0,"embedding":[[1.25,-2.5,0]]}]""";
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TextOverloadsSendAuthenticatedNativeRequests(bool collection)
    {
        using Context context = new("org/model&model=other#fragment+%2F");
        EmbeddingResponse response = collection
            ? await context.Model.EmbedAsync(new[] { " text\n" }).WaitAsync(Watchdog)
            : await context.Model.EmbedAsync(" text\n").WaitAsync(Watchdog);

        Assert.AreEqual(" text\n", context.Payload.GetProperty("content").GetString());
        Assert.AreEqual(context.Model.Id, context.Payload.GetProperty("model").GetString());
        Assert.IsFalse(context.Payload.TryGetProperty("embd_normalize", out _));
        Assert.AreEqual(1, context.RequestCount);
        Assert.AreEqual(0, response.Results[0].Index);
        CollectionAssert.AreEqual(new float[] { 1.25f, -2.5f, 0 }, response.Results[0].Vectors[0].ToArray());
    }

    [TestMethod]
    public async Task TextBatchPreservesInputOrderAndEveryReturnedVector()
    {
        using Context context = new();
        context.Respond = (_, _) => Task.FromResult(Json("""
                                                         [{"index":1,"embedding":[[3,4],[5,6]]},{"index":0,"embedding":[[1,2]]}]
                                                         """));

        EmbeddingResponse response = await context.Model.EmbedAsync(new[] { "first", "second" }).WaitAsync(Watchdog);

        CollectionAssert.AreEqual(new[] { "first", "second" },
            context.Payload.GetProperty("content").EnumerateArray().Select(value => value.GetString()).ToArray());
        CollectionAssert.AreEqual(new[] { 0, 1 }, response.Results.Select(result => result.Index).ToArray());
        Assert.AreEqual(1, response.Results[0].Vectors.Count);
        Assert.AreEqual(2, response.Results[1].Vectors.Count);
        CollectionAssert.AreEqual(new float[] { 1, 2 }, response.Results[0].Vectors[0].ToArray());
        CollectionAssert.AreEqual(new float[] { 3, 4 }, response.Results[1].Vectors[0].ToArray());
        CollectionAssert.AreEqual(new float[] { 5, 6 }, response.Results[1].Vectors[1].ToArray());
    }

    [TestMethod]
    public async Task ResponsesPreserveFiniteFloatValuesWithoutNormalization()
    {
        using Context context = new();
        context.Respond = (_, _) => Task.FromResult(Json("""
                                                         [{"index":0,"embedding":[[3.4028235e38,-3.4028235e38,1e-45,-0],[0,0,0,0]]}]
                                                         """));

        EmbeddingResponse response = await context.Model.EmbedAsync("text").WaitAsync(Watchdog);

        float[] expected = [float.MaxValue, float.MinValue, float.Epsilon, -0f];
        CollectionAssert.AreEqual(expected.Select(BitConverter.SingleToInt32Bits).ToArray(),
            response.Results[0].Vectors[0].ToArray().Select(BitConverter.SingleToInt32Bits).ToArray());
        CollectionAssert.AreEqual(new float[4], response.Results[0].Vectors[1].ToArray());
    }

    [TestMethod]
    public async Task RequestOverloadSendsOrderedMediaAndNormalization()
    {
        using Context context = new();
        byte[] image = [0, 1, 255];
        byte[] audio = [2, 3];
        EmbeddingRequest request = new([
            EmbeddingContent.FromParts(EmbeddingPart.Text("before"), EmbeddingPart.Image(image),
                EmbeddingPart.Text("between"), EmbeddingPart.Audio(audio), EmbeddingPart.Text("after"))
        ]) { Normalization = -1 };

        await context.Model.EmbedAsync(request).WaitAsync(Watchdog);

        Assert.AreEqual(-1, context.Payload.GetProperty("embd_normalize").GetInt32());
        JsonElement content = context.Payload.GetProperty("content");
        Assert.AreEqual("before<media>between<media>after", content.GetProperty("prompt_string").GetString());
        JsonElement media = content.GetProperty("multimodal_data");
        CollectionAssert.AreEqual(image, Convert.FromBase64String(media[0].GetString()!));
        CollectionAssert.AreEqual(audio, Convert.FromBase64String(media[1].GetString()!));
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

        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => context.Model.EmbedAsync("text").WaitAsync(Watchdog));

        StringAssert.Contains(error.Message, context.Model.Id);
        Assert.AreEqual(0, context.RequestCount);
        context.Model.InitializeModelProperties(new ModelPropsDto());
        await context.Model.EmbedAsync("text").WaitAsync(Watchdog);
        Assert.AreEqual(1, context.RequestCount);
    }

    [TestMethod]
    [DataRow("unsupported")]
    [DataRow("empty-marker")]
    [DataRow("literal-marker")]
    public async Task InvalidMediaFailsBeforeHttpAndReleasesSemaphore(string kind)
    {
        using Context context = new();
        context.Model.InitializeModelProperties(new ModelPropsDto
        {
            MediaMarker = kind == "empty-marker" ? "" : "<media>",
            Modalities = new ModalitiesDto { Vision = kind != "unsupported" }
        });
        EmbeddingRequest request = new([
            EmbeddingContent.FromParts(EmbeddingPart.Text(kind == "literal-marker" ? "<media>" : "text"),
                EmbeddingPart.Image(new byte[] { 1 }))
        ]);
        Func<Task> action = () => context.Model.EmbedAsync(request).WaitAsync(Watchdog);
        switch (kind)
        {
            case "unsupported": await Assert.ThrowsExactlyAsync<NotSupportedException>(action); break;
            case "empty-marker": await Assert.ThrowsExactlyAsync<InvalidOperationException>(action); break;
            default: await Assert.ThrowsExactlyAsync<ArgumentException>(action); break;
        }

        Assert.AreEqual(0, context.RequestCount);
        await context.Model.EmbedAsync("text").WaitAsync(Watchdog);
    }

    [TestMethod]
    public void OverloadsRejectInvalidInputsBeforeHttp()
    {
        using Context context = new();
        Assert.ThrowsExactly<ArgumentNullException>(() => context.Model.EmbedAsync((EmbeddingRequest)null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => context.Model.EmbedAsync((string)null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => context.Model.EmbedAsync((IEnumerable<string>)null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => context.Model.EmbedAsync(new[] { "text", null! }));
        Assert.ThrowsExactly<ArgumentException>(() => context.Model.EmbedAsync(""));
        Assert.ThrowsExactly<ArgumentException>(() => context.Model.EmbedAsync(Array.Empty<string>()));
        Assert.ThrowsExactly<ArgumentException>(() => context.Model.EmbedAsync(new[] { "text", "" }));
        Assert.AreEqual(0, context.RequestCount);
    }

    [TestMethod]
    [DataRow("", 1)]
    [DataRow("{", 1)]
    [DataRow("null", 1)]
    [DataRow("{}", 1)]
    [DataRow("[]", 1)]
    [DataRow("[null]", 1)]
    [DataRow("[{}]", 1)]
    [DataRow("[{\"embedding\":[[1]]}]", 1)]
    [DataRow("[{\"index\":0}]", 1)]
    [DataRow("[{\"index\":null,\"embedding\":[[1]]}]", 1)]
    [DataRow("[{\"index\":0.5,\"embedding\":[[1]]}]", 1)]
    [DataRow("[{\"index\":-1,\"embedding\":[[1]]}]", 1)]
    [DataRow("[{\"index\":1,\"embedding\":[[1]]}]", 1)]
    [DataRow("[{\"index\":0,\"embedding\":null}]", 1)]
    [DataRow("[{\"index\":0,\"embedding\":[]}]", 1)]
    [DataRow("[{\"index\":0,\"embedding\":[null]}]", 1)]
    [DataRow("[{\"index\":0,\"embedding\":[[]]}]", 1)]
    [DataRow("[{\"index\":0,\"embedding\":[1,2]}]", 1)]
    [DataRow("[{\"index\":0,\"embedding\":[[null]]}]", 1)]
    [DataRow("[{\"index\":0,\"embedding\":[[\"NaN\"]]}]", 1)]
    [DataRow("[{\"index\":0,\"embedding\":[[\"Infinity\"]]}]", 1)]
    [DataRow("[{\"index\":0,\"embedding\":[[-1e1000]]}]", 1)]
    [DataRow("[{\"index\":0,\"embedding\":[[1],[2,3]]}]", 1)]
    [DataRow("[{\"index\":0,\"embedding\":[[1]]}]", 2)]
    [DataRow("[{\"index\":0,\"embedding\":[[1]]},{\"index\":1,\"embedding\":[[2]]}]", 1)]
    [DataRow("[{\"index\":0,\"embedding\":[[1]]},{\"index\":0,\"embedding\":[[2]]}]", 2)]
    [DataRow("[{\"index\":0,\"embedding\":[[1]]},{\"index\":2,\"embedding\":[[2]]}]", 2)]
    [DataRow("[{\"index\":0,\"embedding\":[[1]]},{\"index\":1,\"embedding\":[[2,3]]}]", 2)]
    public async Task UnusableResponsesThrowJsonExceptionAndReleaseSemaphore(string body, int count)
    {
        using Context context = new();
        context.Respond = (_, _) => Task.FromResult(Json(body));

        await Assert.ThrowsExactlyAsync<JsonException>(() => context.Model.EmbedAsync(Enumerable.Repeat("text", count)).WaitAsync(Watchdog));

        context.Respond = (_, _) => Task.FromResult(Json(SingleResponse));
        await context.Model.EmbedAsync("text").WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    [DataRow("{\"error\":{\"code\":123,\"message\":\"server detail\"}}")]
    [DataRow("{")]
    [DataRow("")]
    public async Task HttpErrorsPreserveStatusAndAvailableServerDetails(string body)
    {
        using Context context = new();
        context.Respond = (_, _) => Task.FromResult(Json(body, HttpStatusCode.ServiceUnavailable));

        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => context.Model.EmbedAsync("text").WaitAsync(Watchdog));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        if (body.Contains("server detail"))
        {
            StringAssert.Contains(error.Message, "123");
            StringAssert.Contains(error.Message, "server detail");
        }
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
                Assert.IsTrue(request.RequestUri.AbsolutePath is "/api/embedding" or "/api/models/load" or "/api/models/unload");
                this.Payload = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
                Interlocked.Increment(ref this.requestCount);
                return await this.Respond(request.RequestUri.AbsolutePath, token);
            }));
            this.client = new RestClient(new Uri("http://localhost/api/"), "test-key", this.HttpClient);
            this.Model = new EmbeddingModel(id, this.client, this.lifetime.Token);
            this.Model.InitializeModelProperties(new ModelPropsDto
            {
                MediaMarker = "<media>", Modalities = new ModalitiesDto { Vision = true, Audio = true, Video = true }
            });
        }

        public EmbeddingModel Model { get; }
        public HttpClient HttpClient { get; }
        public JsonElement Payload { get; private set; }
        public int RequestCount => Volatile.Read(ref this.requestCount);
        public CancellationToken LifetimeToken => this.lifetime.Token;

        public Func<string, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; }
            = (path, _) => Task.FromResult(Json(path == "/api/embedding" ? SingleResponse : "{\"success\":true}"));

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