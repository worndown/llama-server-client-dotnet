using System.Net;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.Embeddings;
using LLamaServerClient.Reranking;
using LLamaServerClient.Server;

namespace UnitTests;

public sealed partial class ServerStartupTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task ExactDiscoveryOrderAndAuthenticationPrecedePublication(bool router, bool prefix)
    {
        await using Context context = new() { Router = router };
        if (prefix)
        {
            context.Options.Add("api-prefix", "/sdk");
        }

        if (router)
        {
            context.Listing = """{"data":[{"id":"local-chat","status":{"value":"unloaded"}}]}""";
        }

        await using LLamaServer server = await context.StartAsync().WaitAsync(Watchdog);
        string root = prefix ? "/sdk" : "";
        string[] expected = router
            ? [root + "/health", root + "/props", root + "/models", root + "/models/sse"]
            : [root + "/health", root + "/props", root + "/models", root + "/props?model=neutral", root + "/models/sse"];
        CollectionAssert.AreEqual(expected, context.Requests.Take(expected.Length).Select(request => request.Target).ToArray());
        Assert.AreEqual(prefix ? "fixture-key" : null, context.Requests[0].Bearer);
        Assert.IsTrue(context.Requests.Skip(1).All(request => request.Bearer == "fixture-key"));
        Assert.AreEqual(router, server.RouterMode);
        Assert.AreEqual(router ? ModelStatus.Unloaded : ModelStatus.Loaded, server.Models.Single().Status);
        Assert.AreEqual(!router, server.Models.Single().PropertiesInitialized);
        Assert.AreEqual(1, context.Launches);
        await server.DisposeAsync();
        Assert.AreEqual(0, context.Clock.ActiveTimers);
        Assert.IsTrue(context.Streams.All(stream => stream.Disposed));
    }

    [TestMethod]
    [DataRow("/props")]
    [DataRow("/models")]
    [DataRow("/props?model=neutral")]
    [DataRow("/models/sse")]
    public async Task EachDiscoveryStageMustFinishBeforeReturn(string target)
    {
        await using Context context = new();
        TaskCompletionSource entered = Signal(), release = Signal();
        context.Respond = async (request, token) =>
        {
            if (request.RequestUri!.PathAndQuery == target)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }

            return await context.DefaultResponse(request, token);
        };
        Task<LLamaServer> start = context.StartAsync();
        await entered.Task.WaitAsync(Watchdog);
        Assert.IsFalse(start.IsCompleted);
        release.SetResult();
        await using LLamaServer server = await start.WaitAsync(Watchdog);
        Assert.IsTrue(server.Models.Single().PropertiesInitialized);
    }

    [TestMethod]
    public async Task LoadingHealthUsesExactExponentialDelaysAndOneInitialization()
    {
        await using Context context = new();
        int probes = 0;
        context.Respond = (request, token) => request.RequestUri!.AbsolutePath == "/health" && ++probes <= 6
            ? Task.FromResult(Json("""{"error":{"code":503,"type":"unavailable_error"}}""", HttpStatusCode.ServiceUnavailable))
            : context.DefaultResponse(request, token);
        Task<LLamaServer> start = context.StartAsync();
        foreach (int milliseconds in new[] { 50, 100, 200, 400, 500, 500 })
        {
            await UntilAsync(() => context.Clock.NextDelay == TimeSpan.FromMilliseconds(milliseconds));
            Assert.IsFalse(start.IsCompleted);
            Assert.AreEqual(0, context.Active);
            context.Clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
        }

        await using LLamaServer server = await start.WaitAsync(Watchdog);
        Assert.AreEqual(7, probes);
        Assert.AreEqual(1, context.Requests.Count(request => request.Target == "/props"));
        Assert.AreEqual(1, context.Requests.Count(request => request.Target == "/models/sse"));
    }

    [TestMethod]
    public async Task IndividualProbeBodyTimeoutDisposesItAndRetriesWithinOverallBudget()
    {
        await using Context context = new();
        ControlledEventStream body = new();
        int probes = 0;
        context.Respond = (request, token) => request.RequestUri!.AbsolutePath == "/health" && ++probes == 1
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) })
            : context.DefaultResponse(request, token);
        Task<LLamaServer> start = context.StartAsync();
        await body.ReadStarted.Task.WaitAsync(Watchdog);
        Assert.AreEqual(TimeSpan.FromSeconds(2), context.Clock.NextDelay);
        context.Clock.Advance(TimeSpan.FromSeconds(2));
        await UntilAsync(() => context.Clock.NextDelay == TimeSpan.FromMilliseconds(50));
        Assert.IsTrue(body.Disposed);
        Assert.AreEqual(1, probes);
        context.Clock.Advance(TimeSpan.FromMilliseconds(50));
        await using LLamaServer server = await start.WaitAsync(Watchdog);
        Assert.AreEqual(2, probes);
    }

    [TestMethod]
    [DataRow("embedding", typeof(EmbeddingModel))]
    [DataRow("embeddings", typeof(EmbeddingModel))]
    [DataRow("rerank", typeof(RerankerModel))]
    [DataRow("reranking", typeof(RerankerModel))]
    public async Task ExplicitModelKindWinsOverNeutralFilenameWithoutCopyingArguments(string option, Type expected)
    {
        await using Context context = new();
        context.Options.Add(option, true);
        await using LLamaServer server = await context.StartAsync().WaitAsync(Watchdog);
        Assert.AreEqual(expected, server.Models.Single().GetType());
        Assert.IsTrue(server.Models.Single().PropertiesInitialized);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MissingStatusDerivesResidencyFromModelProperties(bool sleeping)
    {
        await using Context context = new() { Properties = sleeping ? """{"is_sleeping":true}""" : "{}" };
        await using LLamaServer server = await context.StartAsync().WaitAsync(Watchdog);
        Assert.AreEqual(sleeping ? ModelStatus.Sleeping : ModelStatus.Loaded, server.Models.Single().Status);
        Assert.IsTrue(server.Models.Single().PropertiesInitialized);
    }

    [TestMethod]
    [DataRow("unloaded")]
    [DataRow("loading")]
    [DataRow("unknown")]
    public async Task ExplicitNonresidentSingleModelFailsBeforePropertyRead(string status)
    {
        await using Context context = new() { Listing = $$$"""{"data":[{"id":"neutral","status":{"value":"{{{status}}}"}}]}""" };
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => context.StartAsync());
        StringAssert.Contains(error.Message, "nonresident");
        Assert.IsFalse(context.Requests.Any(request => request.Target.Contains('?')));
        Assert.AreEqual(1, context.Child.Stops);
        Assert.IsTrue(context.TransportDisposed);
    }

    [TestMethod]
    [DataRow("health", 401, "{}", typeof(HttpRequestException))]
    [DataRow("health", 403, "{}", typeof(HttpRequestException))]
    [DataRow("health", 307, "{}", typeof(HttpRequestException))]
    [DataRow("health", 500, "{}", typeof(HttpRequestException))]
    [DataRow("health", 200, "{}", typeof(HttpRequestException))]
    [DataRow("health", 200, "{", typeof(JsonException))]
    [DataRow("health", 503, "{\"error\":{\"code\":503,\"type\":\"other\"}}", typeof(HttpRequestException))]
    [DataRow("props", 200, "{", typeof(JsonException))]
    [DataRow("props", 200, "{\"role\":\"router\"}", typeof(InvalidOperationException))]
    [DataRow("models", 200, "{\"data\":[]}", typeof(InvalidOperationException))]
    [DataRow("models", 200, "{\"data\":[{\"id\":\"a\"},{\"id\":\"b\"}]}", typeof(InvalidOperationException))]
    [DataRow("models", 200, "{\"data\":[{\"id\":\"a\",\"status\":null}]}", typeof(JsonException))]
    [DataRow("models", 200, "{\"data\":[{\"id\":\"a\",\"status\":42}]}", typeof(JsonException))]
    [DataRow("models", 200, "{\"data\":[{\"id\":\"a\",\"status\":{\"value\":null}}]}", typeof(JsonException))]
    [DataRow("models/sse", 403, "{}", typeof(HttpRequestException))]
    [DataRow("props?model=neutral", 200, "null", typeof(JsonException))]
    [DataRow("props?model=neutral", 200, "{\"default_generation_settings\":null}", typeof(JsonException))]
    public async Task FatalResponsesFailOnceAndKeepTheInitiatingCause(string route, int status, string json, Type expected)
    {
        await using Context context = new();
        context.Respond = (request, token) => request.RequestUri!.PathAndQuery == "/" + route
            ? Task.FromResult(Json(json, (HttpStatusCode)status))
            : context.DefaultResponse(request, token);
        Exception? failure = null;
        try
        {
            await context.StartAsync().WaitAsync(Watchdog);
        }
        catch (Exception error)
        {
            failure = error;
        }

        Assert.IsNotNull(failure);
        Assert.AreEqual(expected, failure.GetType());
        if (failure is HttpRequestException http)
        {
            Assert.AreEqual((HttpStatusCode)status, http.StatusCode);
        }

        Assert.AreEqual(1, context.Requests.Count(request => request.Target == "/" + route));
        Assert.AreEqual(1, context.Child.Stops);
        Assert.IsTrue(context.Child.Rollback);
        Assert.IsTrue(context.TransportDisposed);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
        Assert.AreEqual(0, context.Active);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(2)]
    public async Task RouterAcceptsEmptyAndMultipleNonresidentPresetsWithoutLoadingThem(int count)
    {
        await using Context context = new()
        {
            Router = true,
            Listing = JsonSerializer.Serialize(new
            {
                data = Enumerable.Range(0, count).Select(index => new
                    { id = "model-" + index, status = new { value = "unloaded" } })
            })
        };
        await using LLamaServer server = await context.StartAsync().WaitAsync(Watchdog);
        Assert.AreEqual(count, server.Models.Count);
        Assert.IsFalse(context.Requests.Any(request => request.Target.Contains('?') || request.Target.EndsWith("/load")));
    }

    [TestMethod]
    public async Task RouterRequiresAnExplicitRouterRoleBeforeDiscovery()
    {
        await using Context context = new() { Router = true, Role = "{}" };
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => context.StartAsync());
        Assert.IsFalse(context.Requests.Any(request => request.Target == "/models"));
    }

    [TestMethod]
    public async Task RouterStatuslessEntriesKeepTheirExistingUnknownBehavior()
    {
        await using Context context = new() { Router = true };
        await using LLamaServer server = await context.StartAsync().WaitAsync(Watchdog);
        Assert.AreEqual(ModelStatus.Unknown, server.Models.Single().Status);
        Assert.IsFalse(server.Models.Single().PropertiesInitialized);
        Assert.IsFalse(context.Requests.Any(request => request.Target.Contains('?')));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ModelKindComesOnlyFromEnabledOptionNames(bool disabledFlag)
    {
        await using Context context = new();
        context.Options.Add(disabledFlag ? "embedding" : "fixture-value", disabledFlag ? false : "--reranking");
        await using LLamaServer server = await context.StartAsync().WaitAsync(Watchdog);
        Assert.IsInstanceOfType<ChatCompletionModel>(server.Models.Single());
    }
}