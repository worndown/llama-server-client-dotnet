using System.Net;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.DTO;
using LLamaServerClient.Embeddings;
using LLamaServerClient.Server;

namespace UnitTests;

public sealed partial class EmbeddingModelTests
{
    [TestMethod]
    public async Task SleepingRequestsAwaitHttpWithoutWaitingForStatusEvents()
    {
        using Context context = new();
        context.Model.InitializeModelProperties(new ModelPropsDto { IsSleeping = true });
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource started = NewSignal();
        context.Respond = (_, token) =>
        {
            started.SetResult();
            return response.Task.WaitAsync(token);
        };

        Task<EmbeddingResponse> embedding = context.Model.EmbedAsync("text");
        await started.Task.WaitAsync(Watchdog);
        Assert.IsFalse(embedding.IsCompleted);
        Assert.AreEqual(ModelStatus.Sleeping, context.Model.Status);
        response.SetResult(Json(SingleResponse));
        await embedding.WaitAsync(Watchdog);
        Assert.AreEqual(ModelStatus.Sleeping, context.Model.Status);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task EmbeddingSerializesLoadAndUnloadRequests(bool load)
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource started = NewSignal();
        TaskCompletionSource lifecycleStarted = NewSignal();
        context.Respond = (path, token) =>
        {
            if (path == "/api/embedding")
            {
                started.SetResult();
                return response.Task.WaitAsync(token);
            }

            lifecycleStarted.SetResult();
            context.Model.SetModelStatus(load ? ModelStatus.Loaded : ModelStatus.Unloaded);
            return Task.FromResult(Json("{\"success\":true}"));
        };

        Task embedding = context.Model.EmbedAsync("text");
        await started.Task.WaitAsync(Watchdog);
        Task lifecycle = load ? context.Model.LoadAsync() : context.Model.UnloadAsync();
        Assert.IsFalse(lifecycle.IsCompleted);
        Assert.AreEqual(1, context.RequestCount);
        response.SetResult(Json(SingleResponse));
        await Task.WhenAll(embedding, lifecycle).WaitAsync(Watchdog);
        await lifecycleStarted.Task.WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task QueuedEmbeddingChecksReadinessAfterLifecycleCompletion(bool load)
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

            return Task.FromResult(Json(path == "/api/embedding" ? SingleResponse : "{\"success\":true}"));
        };

        Task lifecycle = load ? context.Model.LoadAsync() : context.Model.UnloadAsync();
        await started.Task.WaitAsync(Watchdog);
        Task embedding = context.Model.EmbedAsync("text");
        Assert.IsFalse(embedding.IsCompleted);
        Assert.AreEqual(1, context.RequestCount);
        if (load)
        {
            context.Model.InitializeModelProperties(new ModelPropsDto());
        }
        else
        {
            context.Model.SetModelStatus(ModelStatus.Unloaded);
        }

        await lifecycle.WaitAsync(Watchdog);
        if (load)
        {
            await embedding.WaitAsync(Watchdog);
            Assert.AreEqual(2, context.RequestCount);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => embedding.WaitAsync(Watchdog));
            Assert.AreEqual(1, context.RequestCount);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task QueuedRequestsUseCurrentModalitiesAndMarker(bool supported)
    {
        using Context context = new();
        EmbeddingRequest request = new([EmbeddingContent.FromParts(EmbeddingPart.Image(new byte[] { 1 }))]);
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource started = NewSignal();
        context.Respond = (_, token) =>
        {
            started.TrySetResult();
            return response.Task.WaitAsync(token);
        };

        Task first = context.Model.EmbedAsync("text");
        await started.Task.WaitAsync(Watchdog);
        Task next = context.Model.EmbedAsync(request);
        context.Model.InitializeModelProperties(new ModelPropsDto
        {
            MediaMarker = "[updated]", Modalities = new ModalitiesDto { Vision = supported }
        });
        context.Respond = (_, _) => Task.FromResult(Json(SingleResponse));
        response.SetResult(Json(SingleResponse));
        await first.WaitAsync(Watchdog);
        if (supported)
        {
            await next.WaitAsync(Watchdog);
            Assert.AreEqual("[updated]", context.Payload.GetProperty("content").GetProperty("prompt_string").GetString());
            Assert.AreEqual(2, context.RequestCount);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => next.WaitAsync(Watchdog));
            Assert.AreEqual(1, context.RequestCount);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CallerCancellationReleasesActiveOrQueuedRequest(bool queued)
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

        Task first = context.Model.EmbedAsync("text", queued ? default : caller.Token);
        await started.Task.WaitAsync(Watchdog);
        Task canceled = queued ? context.Model.EmbedAsync("queued", caller.Token) : first;
        caller.Cancel();
        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => canceled.WaitAsync(Watchdog));
        Assert.AreEqual(caller.Token, error.CancellationToken);
        Assert.AreEqual(1, context.RequestCount);
        if (queued)
        {
            Assert.IsFalse(first.IsCompleted);
            response.SetResult(Json(SingleResponse));
            await first.WaitAsync(Watchdog);
        }

        context.Respond = (_, _) => Task.FromResult(Json(SingleResponse));
        await context.Model.EmbedAsync("next").WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    public async Task PreCanceledCallerTakesPrecedenceOverDisposalAndTerminalFailure()
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        caller.Cancel();
        context.Model.FailOperations(new IOException("terminal failure"));
        context.CancelLifetime();

        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => context.Model.EmbedAsync("text", caller.Token).WaitAsync(Watchdog));

        Assert.AreEqual(caller.Token, error.CancellationToken);
        Assert.AreEqual(0, context.RequestCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CallerCancellationTakesPrecedenceOverTerminalFailureDuringHttp(bool cancelCaller)
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        TaskCompletionSource release = NewSignal();
        TaskCompletionSource started = NewSignal();
        context.Respond = async (_, token) =>
        {
            started.SetResult();

            // Delay observing cancellation until both sources have been canceled.
            await release.Task;
            token.ThrowIfCancellationRequested();
            return Json(SingleResponse);
        };

        Task embedding = context.Model.EmbedAsync("text", caller.Token);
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
            OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => embedding.WaitAsync(Watchdog));
            Assert.AreEqual(caller.Token, error.CancellationToken);
        }
        else
        {
            IOException error = await Assert.ThrowsExactlyAsync<IOException>(() => embedding.WaitAsync(Watchdog));
            Assert.AreSame(original, error);
        }
    }

    [TestMethod]
    [DataRow("canceled")]
    [DataRow("io")]
    [DataRow("http")]
    [DataRow("disposed")]
    public async Task ShutdownCancelsActiveAndQueuedRequestsAndRejectsFutureRequests(string kind)
    {
        using Context context = new();
        TaskCompletionSource started = NewSignal();
        context.Respond = async (_, token) =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
                if (kind == "canceled")
                {
                    throw;
                }

                throw kind switch
                {
                    "io" => new IOException("interrupted request"),
                    "http" => new HttpRequestException("interrupted request"),
                    _ => (Exception)new ObjectDisposedException("request")
                };
            }

            return Json(SingleResponse);
        };

        Task active = context.Model.EmbedAsync("text");
        await started.Task.WaitAsync(Watchdog);
        Task queued = context.Model.EmbedAsync("queued");
        context.CancelLifetime();
        await Assert.ThrowsAsync<OperationCanceledException>(() => active.WaitAsync(Watchdog));
        await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(Watchdog));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => context.Model.EmbedAsync("future").WaitAsync(Watchdog));
        Assert.AreEqual(1, context.RequestCount);
    }

    [TestMethod]
    public async Task NativeHttpTimeoutIsPreservedAndSemaphoreCanBeReused()
    {
        using Context context = new();
        context.HttpClient.Timeout = TimeSpan.FromMilliseconds(50);
        context.Respond = async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json(SingleResponse);
        };

        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => context.Model.EmbedAsync("text").WaitAsync(Watchdog));

        Assert.IsInstanceOfType<TimeoutException>(error.InnerException);
        context.Respond = (_, _) => Task.FromResult(Json(SingleResponse));
        await context.Model.EmbedAsync("next").WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow("remove")]
    [DataRow("terminal")]
    [DataRow("shutdown")]
    public async Task ServerEventsAndDisposalInterruptActiveAndQueuedEmbeddingRequests(string kind)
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

        // /props initializes Loaded; only the startup snapshot publishes Sleeping after applying model metadata.
        await UntilAsync(() => model.IsSleeping && model.PropertiesInitialized);
        Task active = model.EmbedAsync("text");
        Task dispatchedOrCompleted = await Task.WhenAny(started.Task, active).WaitAsync(Watchdog);
        await dispatchedOrCompleted;
        Assert.IsTrue(started.Task.IsCompletedSuccessfully, "The active request must reach the HTTP handler.");
        Task queued = model.EmbedAsync("queued");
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
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => model.EmbedAsync("future").WaitAsync(Watchdog));
        }
        else
        {
            Exception failure = kind == "remove"
                ? await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => active.WaitAsync(Watchdog))
                : await Assert.ThrowsExactlyAsync<JsonException>(() => active.WaitAsync(Watchdog));
            Assert.AreSame(failure, await CaptureFailureAsync(queued));
            Assert.AreSame(failure, await CaptureFailureAsync(model.EmbedAsync("future")));
            if (kind == "remove")
            {
                StringAssert.Contains(failure.Message, "no longer listed");

                // Request cancellation can complete before the updated registry is published.
                await UntilAsync(() => server.Models.Count == 0);
                Assert.AreEqual(0, server.Models.Count);
                Assert.IsNull(server.EventFailure);
            }
            else
            {
                Assert.AreSame(failure, server.EventFailure);
                StringAssert.Contains(failure.StackTrace!, "ResponseValidation");
            }
        }

        Assert.AreEqual(1, embeddingRequests);
    }

    private static async Task UntilAsync(Func<bool> predicate)
    {
        using CancellationTokenSource watchdog = new(Watchdog);
        while (!predicate())
        {
            await Task.Delay(1, watchdog.Token);
        }
    }

    private static async Task<Exception> CaptureFailureAsync(Task task)
    {
        try
        {
            await task.WaitAsync(Watchdog);
        }
        catch (Exception error)
        {
            return error;
        }

        throw new AssertFailedException("The request should have failed.");
    }
}