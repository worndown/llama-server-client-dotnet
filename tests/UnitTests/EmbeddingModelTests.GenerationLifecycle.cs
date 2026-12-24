using System.Net;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.DTO;
using LLamaServerClient.Embeddings;
using LLamaServerClient.Server;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class EmbeddingModelTests
{
    [TestMethod]
    [DataRow(ModelStatus.Unknown)]
    [DataRow(ModelStatus.Unloaded)]
    [DataRow(ModelStatus.Loading)]
    [DataRow(ModelStatus.Downloading)]
    [DataRow(ModelStatus.Incomplete)]
    [DataRow(ModelStatus.Loaded)]
    [DataRow(ModelStatus.Sleeping)]
    public async Task GeneratorRequiresCurrentPropertiesAndSupportsSleepingInference(ModelStatus status)
    {
        using Context context = new();
        context.Model.SetModelStatus(ModelStatus.Unloaded);
        context.Model.SetModelStatus(status);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => context.Model.GenerateAsync(["text"]).WaitAsync(Watchdog));
        Assert.AreEqual(0, context.RequestCount);
        context.Model.InitializeModelProperties(new ModelPropsDto { IsSleeping = true });
        await context.Model.GenerateAsync(["next"]).WaitAsync(Watchdog);
        Assert.AreEqual(ModelStatus.Sleeping, context.Model.Status);
        Assert.AreEqual(1, context.RequestCount);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task GeneratorSerializesLoadAndUnloadRequests(bool load)
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource started = NewSignal();
        context.Respond = (path, token) =>
        {
            if (path == "/api/embedding")
            {
                started.SetResult();
                return response.Task.WaitAsync(token);
            }

            context.Model.SetModelStatus(load ? ModelStatus.Loaded : ModelStatus.Unloaded);
            return Task.FromResult(Json("{\"success\":true}"));
        };
        Task generation = context.Model.GenerateAsync(["text"]);
        await started.Task.WaitAsync(Watchdog);
        Task lifecycle = load ? context.Model.LoadAsync() : context.Model.UnloadAsync();
        Assert.IsFalse(lifecycle.IsCompleted);
        Assert.AreEqual(1, context.RequestCount);
        response.SetResult(Json(SingleResponse));
        await Task.WhenAll(generation, lifecycle).WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task QueuedGeneratorChecksReadinessAndDimensionsAfterLifecycleCompletion(bool load)
    {
        using Context context = new();
        context.Model.SetModelStatus(load ? ModelStatus.Unloaded : ModelStatus.Loaded);
        TaskCompletionSource started = NewSignal();
        context.Respond = (path, _) =>
        {
            if (path != "/api/embedding")
            {
                started.SetResult();
            }

            return Task.FromResult(Json(path == "/api/embedding" ? """[{"index":0,"embedding":[[3,4,12]]}]""" : "{\"success\":true}"));
        };
        Task lifecycle = load ? context.Model.LoadAsync() : context.Model.UnloadAsync();
        await started.Task.WaitAsync(Watchdog);
        Task<GeneratedEmbeddings<Embedding<float>>> generation = context.Model.GenerateAsync(["text"], new EmbeddingGenerationOptions { Dimensions = 2 });
        Assert.IsFalse(generation.IsCompleted);
        Assert.AreEqual(1, context.RequestCount);
        if (load)
        {
            SetNativeDimensions(context.Model, 3);
            context.Model.InitializeModelProperties(new ModelPropsDto());
        }
        else
        {
            context.Model.SetModelStatus(ModelStatus.Unloaded);
        }

        await lifecycle.WaitAsync(Watchdog);
        if (load)
        {
            GeneratedEmbeddings<Embedding<float>> result = await generation.WaitAsync(Watchdog);
            CollectionAssert.AreEqual(new float[] { 0.6f, 0.8f }, result[0].Vector.ToArray());
            Assert.AreEqual(2, context.RequestCount);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => generation.WaitAsync(Watchdog));
            Assert.AreEqual(1, context.RequestCount);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GeneratorCancellationReleasesActiveAndQueuedRequests(bool queued)
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource started = NewSignal();
        context.Respond = (_, token) =>
        {
            started.TrySetResult();
            return response.Task.WaitAsync(token);
        };
        Task active = context.Model.GenerateAsync(["text"], cancellationToken: queued ? default : caller.Token);
        await started.Task.WaitAsync(Watchdog);
        Task canceled = queued ? context.Model.GenerateAsync(["queued"], cancellationToken: caller.Token) : active;
        caller.Cancel();
        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => canceled.WaitAsync(Watchdog));
        Assert.AreEqual(caller.Token, error.CancellationToken);
        Assert.AreEqual(1, context.RequestCount);
        if (queued)
        {
            Assert.IsFalse(active.IsCompleted);
            response.SetResult(Json(SingleResponse));
            await active.WaitAsync(Watchdog);
        }

        context.Respond = (_, _) => Task.FromResult(Json(SingleResponse));
        await context.Model.GenerateAsync(["next"]).WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    public async Task GeneratorPreCanceledCallerTakesPrecedenceOverTerminalFailureAndShutdown()
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        caller.Cancel();
        context.Model.FailOperations(new IOException("terminal failure"));
        context.CancelLifetime();
        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => context.Model.GenerateAsync(["text"], cancellationToken: caller.Token).WaitAsync(Watchdog));
        Assert.AreEqual(caller.Token, error.CancellationToken);
        Assert.AreEqual(0, context.RequestCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GeneratorCallerCancellationTakesPrecedenceOverTerminalFailure(bool cancelCaller)
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        TaskCompletionSource release = NewSignal();
        TaskCompletionSource started = NewSignal();
        context.Respond = async (_, token) =>
        {
            started.SetResult();
            await release.Task;
            token.ThrowIfCancellationRequested();
            return Json(SingleResponse);
        };
        Task generation = context.Model.GenerateAsync(["text"], cancellationToken: caller.Token);
        await started.Task.WaitAsync(Watchdog);
        IOException original = new("terminal failure");
        context.Model.FailOperations(original);
        if (cancelCaller)
        {
            caller.Cancel();
        }

        release.SetResult();
        if (cancelCaller)
        {
            OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => generation.WaitAsync(Watchdog));
            Assert.AreEqual(caller.Token, error.CancellationToken);
        }
        else
        {
            IOException error = await Assert.ThrowsExactlyAsync<IOException>(() => generation.WaitAsync(Watchdog));
            Assert.AreSame(original, error);
        }
    }

    [TestMethod]
    [DataRow("remove")]
    [DataRow("terminal")]
    [DataRow("shutdown")]
    public async Task ServerEventsAndDisposalInterruptActiveAndQueuedGeneratorRequests(string kind)
    {
        using ControlledEventStream events = new();
        TaskCompletionSource started = NewSignal();
        int embeddingRequests = 0;
        int invalidSnapshot = 0;
        using HttpClient httpClient = new(new TestHttpMessageHandler(async (request, token) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/props": return Json(request.RequestUri.Query.Length == 0 ? "{\"role\":\"router\"}" : "{}");
                case "/models": return Json(Volatile.Read(ref invalidSnapshot) != 0 ? "{\"data\":null}" : """{"data":[{"id":"embedding-model","status":{"value":"sleeping"},"architecture":{"input_modalities":["text"]}}]}""");
                case "/models/sse": return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(events) };
                case "/embedding":
                    Interlocked.Increment(ref embeddingRequests);
                    started.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return Json(SingleResponse);
                default: throw new AssertFailedException($"Unexpected request: {request.RequestUri}");
            }
        }));
        await using LLamaServer server = await LLamaServer.ConnectAsync(new Uri("http://localhost/"), httClient: httpClient);
        await events.ReadStarted.Task.WaitAsync(Watchdog);
        EmbeddingModel model = (EmbeddingModel)server.Models[0];
        await UntilAsync(() => model.IsSleeping && model.PropertiesInitialized);
        Task active = model.GenerateAsync(["text"]);
        Task dispatchedOrCompleted = await Task.WhenAny(started.Task, active).WaitAsync(Watchdog);
        await dispatchedOrCompleted;
        Assert.IsTrue(started.Task.IsCompletedSuccessfully);
        Task queued = model.GenerateAsync(["queued"]);
        switch (kind)
        {
            case "remove": events.Publish("""{"model":"embedding-model","event":"model_remove"}"""); break;
            case "terminal":
                Interlocked.Exchange(ref invalidSnapshot, 1);
                events.Publish("""{"event":"models_reload"}""");
                break;
            default: await server.DisposeAsync(); break;
        }

        if (kind == "shutdown")
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => active.WaitAsync(Watchdog));
            await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(Watchdog));
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => model.GenerateAsync(["future"]).WaitAsync(Watchdog));
        }
        else
        {
            Exception failure = kind == "remove"
                ? await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => active.WaitAsync(Watchdog))
                : await Assert.ThrowsExactlyAsync<JsonException>(() => active.WaitAsync(Watchdog));
            Assert.AreSame(failure, await CaptureFailureAsync(queued));
            Assert.AreSame(failure, await CaptureFailureAsync(model.GenerateAsync(["future"])));
            if (kind == "remove")
            {
                await UntilAsync(() => server.Models.Count == 0);
                Assert.IsNull(server.EventFailure);
            }
            else
            {
                Assert.AreSame(failure, server.EventFailure);
            }
        }

        Assert.AreEqual(1, embeddingRequests);
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("{}")]
    [DataRow("[]")]
    [DataRow("[null]")]
    [DataRow("[{\"index\":0}]")]
    [DataRow("[{\"index\":1,\"embedding\":[[1]]}]")]
    [DataRow("[{\"index\":0,\"embedding\":[]}] ")]
    [DataRow("[{\"index\":0,\"embedding\":[[]]}]")]
    [DataRow("[{\"index\":0,\"embedding\":[[1e1000]]}]")]
    public async Task GeneratorMalformedResponsesFailAndReleaseGate(string body)
    {
        using Context context = new();
        context.Respond = (_, _) => Task.FromResult(Json(body));
        await Assert.ThrowsExactlyAsync<JsonException>(() => context.Model.GenerateAsync(["text"]).WaitAsync(Watchdog));
        context.Respond = (_, _) => Task.FromResult(Json(SingleResponse));
        await context.Model.GenerateAsync(["next"]).WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    public async Task GeneratorRejectsEntireBatchWhenLaterPrefixHasZeroNorm()
    {
        using Context context = new();
        SetNativeDimensions(context.Model, 3);
        context.Respond = (_, _) => Task.FromResult(Json("""
                                                         [{"index":0,"embedding":[[3,4,12]]},{"index":1,"embedding":[[0,0,12]]}]
                                                         """));
        JsonException error = await Assert.ThrowsExactlyAsync<JsonException>(() => context.Model.GenerateAsync(["first", "second"],
            new EmbeddingGenerationOptions { Dimensions = 2 }).WaitAsync(Watchdog));
        StringAssert.Contains(error.Message, "Input 1");
        context.Respond = (_, _) => Task.FromResult(Json(SingleResponse));
        await context.Model.GenerateAsync(["next"]).WaitAsync(Watchdog);
    }
}