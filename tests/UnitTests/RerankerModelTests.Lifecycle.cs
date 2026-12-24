using System.Net;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.DTO;
using LLamaServerClient.Reranking;
using LLamaServerClient.Server;

namespace UnitTests;

public sealed partial class RerankerModelTests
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

        Task<RerankingResponse> reranking = context.Model.RerankAsync("query", "text");
        await started.Task.WaitAsync(Watchdog);
        Assert.IsFalse(reranking.IsCompleted);
        Assert.AreEqual(ModelStatus.Sleeping, context.Model.Status);
        response.SetResult(Json(SingleResponse));
        await reranking.WaitAsync(Watchdog);
        Assert.AreEqual(ModelStatus.Sleeping, context.Model.Status);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RerankingSerializesLoadAndUnloadRequests(bool load)
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource started = NewSignal();
        TaskCompletionSource lifecycleStarted = NewSignal();
        context.Respond = (path, token) =>
        {
            if (path == "/api/reranking")
            {
                started.SetResult();
                return response.Task.WaitAsync(token);
            }

            lifecycleStarted.SetResult();
            context.Model.SetModelStatus(load ? ModelStatus.Loaded : ModelStatus.Unloaded);
            return Task.FromResult(Json("{\"success\":true}"));
        };

        Task reranking = context.Model.RerankAsync("query", "text");
        await started.Task.WaitAsync(Watchdog);
        Task lifecycle = load ? context.Model.LoadAsync() : context.Model.UnloadAsync();
        Assert.IsFalse(lifecycle.IsCompleted);
        Assert.AreEqual(1, context.RequestCount);
        response.SetResult(Json(SingleResponse));
        await Task.WhenAll(reranking, lifecycle).WaitAsync(Watchdog);
        await lifecycleStarted.Task.WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task QueuedRerankingChecksReadinessAfterLifecycleCompletion(bool load)
    {
        using Context context = new();
        context.Model.SetModelStatus(load ? ModelStatus.Unloaded : ModelStatus.Loaded);
        TaskCompletionSource started = NewSignal();
        context.Respond = (path, _) =>
        {
            if (path != "/api/reranking")
            {
                started.SetResult();
            }

            return Task.FromResult(Json(path == "/api/reranking" ? SingleResponse : "{\"success\":true}"));
        };

        Task lifecycle = load ? context.Model.LoadAsync() : context.Model.UnloadAsync();
        await started.Task.WaitAsync(Watchdog);
        Task reranking = context.Model.RerankAsync("query", "text");
        Assert.IsFalse(reranking.IsCompleted);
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
            await reranking.WaitAsync(Watchdog);
            Assert.AreEqual(2, context.RequestCount);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => reranking.WaitAsync(Watchdog));
            Assert.AreEqual(1, context.RequestCount);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task QueuedRequestsUseCurrentModalitiesAndMarker(bool supported)
    {
        using Context context = new();
        RerankingRequest request = new(RerankingContent.Text("query"), [RerankingContent.Image(new byte[] { 1 })]);
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource started = NewSignal();
        context.Respond = (_, token) =>
        {
            started.TrySetResult();
            return response.Task.WaitAsync(token);
        };

        Task first = context.Model.RerankAsync("query", "text");
        await started.Task.WaitAsync(Watchdog);
        Task next = context.Model.RerankAsync(request);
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
            Assert.AreEqual("query", context.Payload.GetProperty("query").GetString());
            Assert.AreEqual("AQ==", context.Payload.GetProperty("documents")[0].GetProperty("image")[0].GetString());
            Assert.AreEqual(2, context.RequestCount);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => next.WaitAsync(Watchdog));
            Assert.AreEqual(1, context.RequestCount);
        }
    }

    [TestMethod]
    public async Task RequestsOnSameModelWaitForActiveHttpResponse()
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource started = NewSignal();
        context.Respond = (_, token) =>
        {
            started.SetResult();
            return response.Task.WaitAsync(token);
        };

        Task first = context.Model.RerankAsync("query", "first");
        await started.Task.WaitAsync(Watchdog);
        Task next = context.Model.RerankAsync("query", "next");
        Assert.IsFalse(next.IsCompleted);
        Assert.AreEqual(1, context.RequestCount);
        context.Respond = (_, _) => Task.FromResult(Json(SingleResponse));
        response.SetResult(Json(SingleResponse));

        await Task.WhenAll(first, next).WaitAsync(Watchdog);

        Assert.AreEqual("next", context.Payload.GetProperty("documents")[0].GetString());
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    [DataRow("<media>", false)]
    [DataRow("[updated]", true)]
    [DataRow("", true)]
    public async Task QueuedRequestsValidateCurrentMarkerAfterReload(string text, bool invalid)
    {
        using Context context = new();
        context.Model.SetModelStatus(ModelStatus.Unloaded);
        TaskCompletionSource started = NewSignal();
        context.Respond = (path, _) =>
        {
            if (path == "/api/models/load")
            {
                started.SetResult();
            }

            return Task.FromResult(Json(path == "/api/reranking" ? SingleResponse : "{\"success\":true}"));
        };

        Task load = context.Model.LoadAsync();
        await started.Task.WaitAsync(Watchdog);
        RerankingRequest request = new(RerankingContent.Text(text.Length == 0 ? "query" : text),
            [RerankingContent.Image(new byte[] { 1 })]);
        Task reranking = context.Model.RerankAsync(request);
        Assert.IsFalse(reranking.IsCompleted);
        Assert.AreEqual(1, context.RequestCount);
        context.Model.InitializeModelProperties(new ModelPropsDto
        {
            MediaMarker = text.Length == 0 ? "" : "[updated]", Modalities = new ModalitiesDto { Vision = true }
        });
        await load.WaitAsync(Watchdog);
        if (invalid)
        {
            if (text.Length == 0)
            {
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => reranking.WaitAsync(Watchdog));
            }
            else
            {
                await Assert.ThrowsExactlyAsync<ArgumentException>(() => reranking.WaitAsync(Watchdog));
            }

            Assert.AreEqual(1, context.RequestCount);
            await context.Model.RerankAsync("query", "next").WaitAsync(Watchdog);
        }
        else
        {
            await reranking.WaitAsync(Watchdog);
            Assert.AreEqual("<media>", context.Payload.GetProperty("query").GetString());
        }

        Assert.AreEqual(2, context.RequestCount);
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

        Task first = context.Model.RerankAsync("query", "text", queued ? default : caller.Token);
        await started.Task.WaitAsync(Watchdog);
        Task canceled = queued ? context.Model.RerankAsync("query", "queued", caller.Token) : first;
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
        await context.Model.RerankAsync("query", "next").WaitAsync(Watchdog);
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

        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => context.Model.RerankAsync("query", "text", caller.Token).WaitAsync(Watchdog));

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

        Task reranking = context.Model.RerankAsync("query", "text", caller.Token);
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
            OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => reranking.WaitAsync(Watchdog));
            Assert.AreEqual(caller.Token, error.CancellationToken);
        }
        else
        {
            IOException error = await Assert.ThrowsExactlyAsync<IOException>(() => reranking.WaitAsync(Watchdog));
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

        Task active = context.Model.RerankAsync("query", "text");
        await started.Task.WaitAsync(Watchdog);
        Task queued = context.Model.RerankAsync("query", "queued");
        context.CancelLifetime();
        await Assert.ThrowsAsync<OperationCanceledException>(() => active.WaitAsync(Watchdog));
        await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(Watchdog));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => context.Model.RerankAsync("query", "future").WaitAsync(Watchdog));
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

        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => context.Model.RerankAsync("query", "text").WaitAsync(Watchdog));

        Assert.IsInstanceOfType<TimeoutException>(error.InnerException);
        context.Respond = (_, _) => Task.FromResult(Json(SingleResponse));
        await context.Model.RerankAsync("query", "next").WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow("remove")]
    [DataRow("terminal")]
    [DataRow("shutdown")]
    public async Task ServerEventsAndDisposalInterruptActiveAndQueuedRerankingRequests(string kind)
    {
        using ControlledEventStream events = new();
        TaskCompletionSource started = NewSignal();
        int rerankingRequests = 0;
        int invalidSnapshot = 0;
        using HttpClient httpClient = new(new TestHttpMessageHandler(async (request, token) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/props": return Json(request.RequestUri.Query.Length == 0 ? "{\"role\":\"router\"}" : "{}");
                case "/models": return Json(Volatile.Read(ref invalidSnapshot) != 0 ? "{\"data\":null}" : """{"data":[{"id":"reranking-model","status":{"value":"sleeping"},"architecture":{"input_modalities":["text"]}}]}""");
                case "/models/sse": return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(events) };
                case "/reranking":
                    Interlocked.Increment(ref rerankingRequests);
                    started.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return Json(SingleResponse);
                default: throw new AssertFailedException($"Unexpected request: {request.RequestUri}");
            }
        }));
        await using LLamaServer server = await LLamaServer.ConnectAsync(new Uri("http://localhost/"), httClient: httpClient);
        await events.ReadStarted.Task.WaitAsync(Watchdog);
        RerankerModel model = (RerankerModel)server.Models[0];

        // /props initializes Loaded; only the startup snapshot publishes Sleeping after applying model metadata.
        await UntilAsync(() => model.IsSleeping && model.PropertiesInitialized);
        Task active = model.RerankAsync("query", "text");
        Task dispatchedOrCompleted = await Task.WhenAny(started.Task, active).WaitAsync(Watchdog);
        await dispatchedOrCompleted;
        Assert.IsTrue(started.Task.IsCompletedSuccessfully, "The active request must reach the HTTP handler.");
        Task queued = model.RerankAsync("query", "queued");
        switch (kind)
        {
            case "remove": events.Publish("""{"model":"reranking-model","event":"model_remove"}"""); break;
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
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => model.RerankAsync("query", "future").WaitAsync(Watchdog));
        }
        else
        {
            Exception failure = kind == "remove"
                ? await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => active.WaitAsync(Watchdog))
                : await Assert.ThrowsExactlyAsync<JsonException>(() => active.WaitAsync(Watchdog));
            Assert.AreSame(failure, await CaptureFailureAsync(queued));
            Assert.AreSame(failure, await CaptureFailureAsync(model.RerankAsync("query", "future")));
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

        Assert.AreEqual(1, rerankingRequests);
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