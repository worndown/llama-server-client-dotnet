using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.DTO;
using LLamaServerClient.Embeddings;
using LLamaServerClient.Reranking;
using LLamaServerClient.Server;

namespace UnitTests;

[TestClass]
public sealed class ConnectionInitializationTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LoadedRouterModelsHaveDistinctPropertiesWhenConnectionReturns(bool internalOverload)
    {
        using Context context = new();
        context.Models.Data = [ModelDto("alpha", "loaded"), ModelDto("beta", "loaded")];
        context.Properties = (id, _) => Task.FromResult(context.JsonResponse(id == "alpha"
            ? """
              {
                "total_slots": 3,
                "model_ftype": "alpha-type",
                "media_marker": "<image>",
                "default_generation_settings": { "params": { "temperature": 0.25, "top_k": 12 } },
                "modalities": { "vision": true },
                "chat_template_caps": {
                  "supports_tools": true, "supports_tool_calls": true,
                  "supports_reasoning_effort": true, "reasoning_effort_levels": ["low", "high"]
                }
              }
              """
            : """
              {
                "total_slots": 7,
                "model_ftype": "beta-type",
                "media_marker": "<audio>",
                "default_generation_settings": { "params": { "temperature": 0.75, "top_k": 42 } },
                "modalities": { "audio": true, "video": true },
                "chat_template_caps": { "supports_system_role": true, "reasoning_effort_levels": ["medium"] }
              }
              """));

        await using LLamaServer server = await context.ConnectAsync(internalOverload);

        Assert.IsTrue(server.RouterMode);
        Assert.AreEqual("test-build", server.BuildInfo);
        Model alpha = server.Models.Single(model => model.Id == "alpha");
        Model beta = server.Models.Single(model => model.Id == "beta");
        Assert.AreEqual(ModelStatus.Loaded, alpha.Status);
        Assert.AreEqual(ModelStatus.Loaded, beta.Status);
        Assert.IsNotNull(alpha.SamplingSettings);
        Assert.IsNotNull(beta.SamplingSettings);
        Assert.AreEqual(0.25f, alpha.SamplingSettings.Temperature);
        Assert.AreEqual(12, alpha.SamplingSettings.TopK);
        Assert.AreEqual(0.75f, beta.SamplingSettings.Temperature);
        Assert.AreEqual(42, beta.SamplingSettings.TopK);
        Assert.AreEqual(3, alpha.TotalSlots);
        Assert.AreEqual(7, beta.TotalSlots);
        Assert.AreEqual("alpha-type", alpha.FType);
        Assert.AreEqual("beta-type", beta.FType);
        Assert.AreEqual("<image>", alpha.MediaMarker);
        Assert.AreEqual("<audio>", beta.MediaMarker);
        Assert.AreEqual(ModelModalities.Text | ModelModalities.Image, alpha.InputModalities);
        Assert.AreEqual(ModelModalities.Text | ModelModalities.Audio | ModelModalities.Video, beta.InputModalities);
        Assert.AreEqual(ModelCapabilities.Tools | ModelCapabilities.ToolCalls | ModelCapabilities.ReasoningEffort, alpha.Capabilities);
        Assert.AreEqual(ModelCapabilities.SystemRole, beta.Capabilities);
        CollectionAssert.AreEqual(new[] { "low", "high" }, alpha.ReasoningEfforts.ToArray());
        CollectionAssert.AreEqual(new[] { "medium" }, beta.ReasoningEfforts.ToArray());
        CollectionAssert.AreEqual(new[] { "alpha", "beta" }, context.PropertyRequests.ToArray());
        Assert.AreEqual(1, context.SseRequests);
        Assert.IsFalse(server.EventProcessingTask.IsCompleted);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConnectionAwaitsEachInitialPropertyReadBeforeOpeningSse(bool internalOverload)
    {
        using Context context = new();
        using CancellationTokenSource cancellation = new(Watchdog);
        context.Models.Data = [ModelDto("alpha", "loaded"), ModelDto("beta", "loaded")];
        TaskCompletionSource alphaRequested = NewSignal();
        TaskCompletionSource betaRequested = NewSignal();
        TaskCompletionSource<HttpResponseMessage> alphaResponse = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource<HttpResponseMessage> betaResponse = NewCompletion<HttpResponseMessage>();
        context.Properties = (id, token) =>
        {
            (id == "alpha" ? alphaRequested : betaRequested).SetResult();
            return (id == "alpha" ? alphaResponse : betaResponse).Task.WaitAsync(token);
        };

        Task<LLamaServer> connecting = context.ConnectAsync(internalOverload, cancellation.Token);
        await alphaRequested.Task.WaitAsync(Watchdog);
        Assert.IsFalse(connecting.IsCompleted);
        Assert.IsFalse(betaRequested.Task.IsCompleted);
        Assert.AreEqual(0, context.SseRequests);

        alphaResponse.SetResult(context.JsonResponse("{\"total_slots\":2}"));
        await betaRequested.Task.WaitAsync(Watchdog);
        Assert.IsFalse(connecting.IsCompleted);
        Assert.AreEqual(0, context.SseRequests);

        betaResponse.SetResult(context.JsonResponse("{\"total_slots\":4}"));
        await using LLamaServer server = await connecting;
        Assert.AreEqual(2, server.Models[0].TotalSlots);
        Assert.AreEqual(4, server.Models[1].TotalSlots);
        Assert.AreEqual(1, context.SseRequests);
        CollectionAssert.AreEqual(new[] { "alpha", "beta" }, context.PropertyRequests.ToArray());
    }

    [TestMethod]
    [DataRow("a&b", "?model=a%26b")]
    [DataRow("a#b", "?model=a%23b")]
    [DataRow("a?b", "?model=a%3Fb")]
    [DataRow("a=b", "?model=a%3Db")]
    [DataRow("a+b", "?model=a%2Bb")]
    [DataRow("a%2Fb", "?model=a%252Fb")]
    [DataRow("a b", "?model=a%20b")]
    [DataRow("模型", "?model=%E6%A8%A1%E5%9E%8B")]
    [DataRow("org/model", "?model=org%2Fmodel")]
    [DataRow("a&model=beta#fragment", "?model=a%26model%3Dbeta%23fragment")]
    public async Task InitialPropertyQueriesPreserveModelIdentity(string id, string expectedQuery)
    {
        using Context context = new();
        context.Models.Data = [ModelDto(id, "loaded"), ModelDto("beta", "loaded")];
        context.Properties = (requestedId, _) => Task.FromResult(context.JsonResponse(
            requestedId == id ? "{\"total_slots\":3}" : "{\"total_slots\":7}"));

        await using LLamaServer server = await context.ConnectAsync(internalOverload: false);

        Model model = server.Models.Single(candidate => candidate.Id == id);
        Assert.AreEqual(ModelStatus.Loaded, model.Status);
        Assert.AreEqual(3, model.TotalSlots);
        Assert.AreEqual(7, server.Models.Single(candidate => candidate.Id == "beta").TotalSlots);
        CollectionAssert.AreEqual(new[] { id, "beta" }, context.PropertyRequests.ToArray());
        Uri requestUri = context.PropertyRequestUris[0];
        Assert.AreEqual("/props", requestUri.AbsolutePath);
        Assert.AreEqual(expectedQuery, requestUri.Query);
        Assert.AreEqual(string.Empty, requestUri.Fragment);
        Assert.AreEqual(id, Uri.UnescapeDataString(requestUri.Query[7..]));
    }

    [TestMethod]
    [DataRow("embedding-model", "--reranking", null, typeof(RerankerModel))]
    [DataRow("EMBED-model", "--rerank", null, typeof(RerankerModel))]
    [DataRow("reranking-model", "--embedding", null, typeof(EmbeddingModel))]
    [DataRow("RERANK-model", "--embeddings", null, typeof(EmbeddingModel))]
    [DataRow("embedding-model", "--embedding", "--rerank", typeof(RerankerModel))]
    [DataRow("reranking-model", "--reranking", "--embeddings", typeof(RerankerModel))]
    [DataRow("EMBED-model", null, null, typeof(EmbeddingModel))]
    [DataRow("RERANK-model", null, null, typeof(RerankerModel))]
    [DataRow("eMbEd-ReRaNk-model", null, null, typeof(EmbeddingModel))]
    [DataRow("chat-model", null, null, typeof(ChatCompletionModel))]
    [DataRow("chat-model", "--reranking-extra", null, typeof(ChatCompletionModel))]
    [DataRow("chat-model", "--EMBEDDING", null, typeof(ChatCompletionModel))]
    public async Task DiscoveryPrioritizesExplicitFlagsBeforeModelNames(
        string id, string? firstArgument, string? secondArgument, Type expectedType)
    {
        using Context context = new();
        ModelDto dto = ModelDto(id, "unloaded");
        dto.Status.Args = new[] { firstArgument, secondArgument }.OfType<string>().ToList();
        context.Models.Data = [dto];

        await using LLamaServer server = await context.ConnectAsync(internalOverload: false);

        Model model = server.Models.Single();
        Assert.AreEqual(id, model.Id);
        Assert.AreEqual(expectedType, model.GetType());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OnlyInitiallyResidentRouterModelsReceivePropertyRequests(bool internalOverload)
    {
        using Context context = new();
        context.Models.Data =
        [
            ModelDto("unloaded", "unloaded"),
            ModelDto("alpha", "loaded"),
            ModelDto("loading", "loading"),
            ModelDto("downloading", "downloading"),
            ModelDto("sleeping", "sleeping"),
            ModelDto("incomplete", "incomplete"),
            ModelDto("unknown", "unknown"),
            ModelDto("future", "future-status"),
            ModelDto("beta", "loaded")
        ];
        context.Properties = (id, _) => Task.FromResult(context.JsonResponse(
            id == "sleeping" ? "{\"is_sleeping\":true}" : "{}"));

        await using LLamaServer server = await context.ConnectAsync(internalOverload);

        CollectionAssert.AreEqual(new[] { "alpha", "sleeping", "beta" }, context.PropertyRequests.ToArray());
        foreach (ModelDto dto in context.Models.Data)
        {
            Model model = server.Models.Single(model => model.Id == dto.Id);
            Assert.AreEqual(Model.ConvertStatus(dto.Status.Value), model.Status);
            Assert.AreEqual(model.Status == ModelStatus.Sleeping, model.IsSleeping);
            if (model.Status is ModelStatus.Loaded or ModelStatus.Sleeping)
            {
                Assert.IsNotNull(model.SamplingSettings);
            }
            else
            {
                Assert.IsNull(model.SamplingSettings);
                Assert.AreEqual(0, model.TotalSlots);
                Assert.AreEqual(ModelCapabilities.None, model.Capabilities);
            }
        }
    }

    [TestMethod]
    [DataRow(false, "loaded")]
    [DataRow(true, "loaded")]
    [DataRow(false, "unloaded")]
    [DataRow(true, "unloaded")]
    [DataRow(false, "loading")]
    [DataRow(true, "loading")]
    [DataRow(false, "sleeping")]
    [DataRow(true, "sleeping")]
    [DataRow(false, "downloading")]
    [DataRow(true, "downloading")]
    [DataRow(false, "incomplete")]
    [DataRow(true, "incomplete")]
    public async Task SingleModelServerInitializesPropertiesOnlyWhenResident(bool internalOverload, string status)
    {
        using Context context = new() { RouterMode = false };
        context.Models.Data = [ModelDto("single-model.gguf", status)];
        context.Properties = (_, _) => Task.FromResult(context.JsonResponse(JsonSerializer.Serialize(
            new { total_slots = 5, is_sleeping = status == "sleeping" })));

        await using LLamaServer server = await context.ConnectAsync(internalOverload);

        Assert.IsFalse(server.RouterMode);
        Model model = server.Models.Single();
        Assert.AreEqual("single-model", model.Id);
        Assert.AreEqual(Model.ConvertStatus(status), model.Status);
        bool resident = status is "loaded" or "sleeping";
        CollectionAssert.AreEqual(resident ? new[] { "single-model" } : Array.Empty<string>(),
            context.PropertyRequests.ToArray());
        Assert.AreEqual(resident ? 5 : 0, model.TotalSlots);
        Assert.AreEqual(resident, model.SamplingSettings is not null);
        Assert.AreEqual(status == "sleeping", model.IsSleeping);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task StatuslessSingleModelListingUsesPropertiesToInitializeAttachedClient(bool internalOverload, bool sleeping)
    {
        using Context context = new() { RouterMode = false, OmitStatus = true };
        context.Models.Data = [new ModelDto { Id = "single-model.gguf" }];
        context.Properties = (_, _) => Task.FromResult(context.JsonResponse(JsonSerializer.Serialize(
            new { total_slots = 1, is_sleeping = sleeping, default_generation_settings = new { @params = new { temperature = 0.7 } } })));

        await using LLamaServer server = await context.ConnectAsync(internalOverload);

        Model model = server.Models.Single();
        Assert.AreEqual(sleeping ? ModelStatus.Sleeping : ModelStatus.Loaded, model.Status);
        Assert.IsTrue(model.PropertiesInitialized);
        Assert.AreEqual(0.7f, model.SamplingSettings!.Temperature);
        Assert.AreEqual(1, model.TotalSlots);
        CollectionAssert.AreEqual(new[] { "single-model" }, context.PropertyRequests.ToArray());
        Assert.AreEqual(1, context.SseRequests);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task InitialPropertyCancellationCleansUpAndLeavesSuppliedClientUsable(bool internalOverload, bool duringBody)
    {
        using Context context = new();
        using CancellationTokenSource cancellation = new(Watchdog);
        using ControlledEventStream body = new();
        TaskCompletionSource requested = NewSignal();
        TaskCompletionSource<HttpResponseMessage> pending = NewCompletion<HttpResponseMessage>();
        CancellationToken requestToken = default;
        context.Properties = (_, token) =>
        {
            requestToken = token;
            requested.SetResult();
            return duringBody
                ? Task.FromResult(context.StreamResponse(body))
                : pending.Task.WaitAsync(token);
        };

        Task<LLamaServer> connecting = context.ConnectAsync(internalOverload, cancellation.Token);
        await requested.Task.WaitAsync(Watchdog);
        if (duringBody)
        {
            await body.ReadStarted.Task.WaitAsync(Watchdog);
        }

        Assert.IsFalse(connecting.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => connecting);

        if (duringBody)
        {
            Assert.IsTrue(body.CancellationObserved.Task.IsCompletedSuccessfully);
            Assert.IsTrue(body.Disposed);
        }
        else
        {
            Assert.IsTrue(requestToken.IsCancellationRequested);
        }

        await AssertFailedInitializationCleanupAsync(context, internalOverload);
    }

    [TestMethod]
    [DataRow(false, "http")]
    [DataRow(true, "http")]
    [DataRow(false, "json")]
    [DataRow(true, "json")]
    [DataRow(false, "null")]
    [DataRow(true, "null")]
    [DataRow(false, "application")]
    [DataRow(true, "application")]
    [DataRow(false, "transport")]
    [DataRow(true, "transport")]
    public async Task InitialPropertyErrorsPropagateAndCleanUpWithoutDisposingSuppliedClient(bool internalOverload, string kind)
    {
        using Context context = new();
        context.Models.Data = [ModelDto("alpha", "loaded"), ModelDto("beta", "loaded"), ModelDto("gamma", "loaded")];
        IOException original = new("Initial property request failed.");
        context.Properties = (id, _) => id == "alpha"
            ? Task.FromResult(context.JsonResponse("{}"))
            : kind == "transport"
                ? Task.FromException<HttpResponseMessage>(original)
                : Task.FromResult(context.JsonResponse(kind switch
                {
                    "json" => "{",
                    "null" => "null",
                    "application" => "{\"default_generation_settings\":null}",
                    _ => "{}"
                }, kind == "http" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));

        Func<Task> connect = () => context.ConnectAsync(internalOverload);
        switch (kind)
        {
            case "http":
                HttpRequestException httpError = await Assert.ThrowsExactlyAsync<HttpRequestException>(connect);
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, httpError.StatusCode);
                break;
            case "json":
            case "null":
                await Assert.ThrowsExactlyAsync<JsonException>(connect);
                break;
            case "application":
                await Assert.ThrowsExactlyAsync<JsonException>(connect);
                break;
            default:
                IOException error = await Assert.ThrowsExactlyAsync<IOException>(connect);
                Assert.AreSame(original, error);
                break;
        }

        CollectionAssert.AreEqual(new[] { "alpha", "beta" }, context.PropertyRequests.ToArray());
        await AssertFailedInitializationCleanupAsync(context, internalOverload);
    }

    private static async Task AssertFailedInitializationCleanupAsync(Context context, bool internalOverload)
    {
        Assert.AreEqual(0, context.SseRequests);
        Assert.IsFalse(context.Events.ReadStarted.Task.IsCompleted);
        Assert.IsTrue(context.Contents.All(content => content.Disposed));
        using HttpResponseMessage response = await context.HttpClient.GetAsync("http://localhost/props").WaitAsync(Watchdog);
        Assert.IsTrue(response.IsSuccessStatusCode);
        context.Properties = (_, _) => Task.FromResult(context.JsonResponse("{}"));
        await using LLamaServer server = await context.ConnectAsync(internalOverload);
        Assert.IsTrue(server.Models.All(model => model.SamplingSettings is not null));
    }

    private static ModelDto ModelDto(string id, string status) => new()
    {
        Id = id,
        Status = new ModelStatusDto { Value = status }
    };

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TaskCompletionSource<T> NewCompletion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Context : IDisposable
    {
        public Context()
        {
            this.Properties = (_, _) => Task.FromResult(this.JsonResponse("{}"));
            this.HttpClient = new HttpClient(new TestHttpMessageHandler((request, token) =>
            {
                Assert.AreEqual(HttpMethod.Get, request.Method);
                switch (request.RequestUri!.AbsolutePath)
                {
                    case "/props" when request.RequestUri.Query.Length == 0:
                        return Task.FromResult(this.JsonResponse(JsonSerializer.Serialize(new
                        {
                            role = this.RouterMode ? "router" : "model",
                            build_info = "test-build"
                        })));
                    case "/models":
                        System.Text.Json.Nodes.JsonNode listing = JsonSerializer.SerializeToNode(this.Models)!;
                        if (this.OmitStatus)
                        {
                            foreach (JsonNode? model in listing["data"]!.AsArray())
                            {
                                model!.AsObject().Remove("status");
                            }
                        }

                        return Task.FromResult(this.JsonResponse(listing.ToJsonString()));
                    case "/props":
                        string id = Uri.UnescapeDataString(request.RequestUri.Query[7..]);
                        this.PropertyRequestUris.Add(request.RequestUri);
                        this.PropertyRequests.Add(id);
                        return this.Properties(id, token);
                    case "/models/sse":
                        this.SseRequests++;
                        HttpResponseMessage response = this.StreamResponse(this.Events);
                        response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                        return Task.FromResult(response);
                    default:
                        throw new AssertFailedException($"Unexpected request: {request.RequestUri}.");
                }
            }));
        }

        public bool RouterMode { get; set; } = true;
        public bool OmitStatus { get; set; }
        public ModelsResponseDto Models { get; } = new() { Data = [ModelDto("alpha", "loaded")] };
        public HttpClient HttpClient { get; }
        public ControlledEventStream Events { get; } = new();
        public List<string> PropertyRequests { get; } = [];
        public List<Uri> PropertyRequestUris { get; } = [];
        public List<TrackingContent> Contents { get; } = [];
        public int SseRequests { get; private set; }
        public Func<string, CancellationToken, Task<HttpResponseMessage>> Properties { get; set; }

        public void Dispose()
        {
            this.HttpClient.Dispose();
            this.Events.Dispose();
        }

        public Task<LLamaServer> ConnectAsync(bool internalOverload, CancellationToken token = default)
            => (internalOverload
                    ? LLamaServer.ConnectAsync(new Uri("http://localhost/"), this.HttpClient, new SseTiming(), token)
                    : LLamaServer.ConnectAsync(new Uri("http://localhost/"), httClient: this.HttpClient, cancellationToken: token))
                .WaitAsync(Watchdog);

        public HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK)
            => this.StreamResponse(new MemoryStream(Encoding.UTF8.GetBytes(json)), status);

        public HttpResponseMessage StreamResponse(Stream stream, HttpStatusCode status = HttpStatusCode.OK)
        {
            TrackingContent content = new(stream);
            this.Contents.Add(content);
            return new HttpResponseMessage(status) { Content = content };
        }
    }

    private sealed class TrackingContent(Stream stream) : StreamContent(stream)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            this.Disposed = true;
            base.Dispose(disposing);
        }
    }
}