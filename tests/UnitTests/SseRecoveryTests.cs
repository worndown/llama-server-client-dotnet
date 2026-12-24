using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.DTO;
using LLamaServerClient.Server;

namespace UnitTests;

[TestClass]
public sealed partial class SseRecoveryTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task LiveServerStatusChangeCompletesLoadAndUnload()
    {
        const string id = "meta/Llama-3.2-1B-Instruct";
        using Context context = new();
        context.Initial.Data[0] = new ModelDto { Id = id, Status = new ModelStatusDto { Value = "unloaded" } };
        TaskCompletionSource<HttpResponseMessage> properties = NewCompletion<HttpResponseMessage>();
        context.Properties = (_, token) => properties.Task.WaitAsync(token);
        using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        Task load = model.LoadAsync();

        // Captured from llama-server b12977: model_status starts loading,
        // but status_change reports progress and the final loaded state.
        context.Streams[0].Publish("""
                                   {"model":"meta/Llama-3.2-1B-Instruct","event":"model_status","data":{"status":"loading"}}
                                   """);
        context.Streams[0].Publish("""
                                   {"model":"meta/Llama-3.2-1B-Instruct","event":"status_change","data":{"status":"loading","progress":{"stages":["text_model"],"current":"text_model","value":1.0}}}
                                   """);
        context.Streams[0].Publish("""
                                   {"model":"meta/Llama-3.2-1B-Instruct","event":"status_change","data":{"status":"loaded","info":{"id":"meta/Llama-3.2-1B-Instruct","aliases":["meta/Llama-3.2-1B-Instruct"],"tags":[],"object":"model","architecture":{"input_modalities":["text"],"output_modalities":["text"]},"created":1797658151,"owned_by":"llamacpp","meta":{"vocab_type":2,"n_vocab":128256,"n_ctx":8192,"n_ctx_train":131072,"n_embd":2048,"n_params":1235814432,"size":2471764096,"ftype":"BF16"}},"memory":{"n_ctx":8192,"devices":[{"kind":"device","name":"CUDA0","model":2471764096,"context":268435456,"compute":75544704,"total":102641500160,"free":97092894720},{"kind":"host","name":"Host","model":525336576,"context":0,"compute":25217056}]}}}
                                   """);

        await UntilAsync(() => context.PropertyRequests == 1);
        Assert.IsFalse(load.IsCompleted);
        Assert.AreEqual("BF16", model.FType);
        Assert.AreEqual(128256, model.VocabSize);
        properties.SetResult(JsonResponse("{\"total_slots\":4,\"model_ftype\":\"BF16\"}"));
        await load.WaitAsync(Watchdog);
        Assert.AreEqual(ModelStatus.Loaded, model.Status);
        Assert.AreEqual("BF16", model.FType);
        Assert.AreEqual(4, model.TotalSlots);
        Assert.AreEqual(1, context.PropertyRequests);
        Task unload = model.UnloadAsync();
        context.Streams[0].Publish("""
                                   {"model":"meta/Llama-3.2-1B-Instruct","event":"status_change","data":{"status":"unloaded","exit_code":0}}
                                   """);
        await unload.WaitAsync(Watchdog);
        Assert.AreEqual(ModelStatus.Unloaded, model.Status);
        Assert.AreEqual(2, context.OperationRequests);
        Assert.AreEqual(1, context.OpenCount);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    public async Task ConnectionWaitsForHeadersButDoesNotRequireAnEvent()
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        context.Open = (_, token) => response.Task.WaitAsync(token);
        Task<LLamaServer> connecting = context.ConnectAsync();
        await UntilAsync(() => context.OpenCount == 1);
        Assert.IsFalse(connecting.IsCompleted);
        ControlledEventStream stream = context.NewStream();
        response.SetResult(StreamResponse(stream));

        using LLamaServer server = await connecting.WaitAsync(Watchdog);
        await stream.ReadStarted.Task.WaitAsync(Watchdog);
        Assert.AreEqual(1, context.OpenCount);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    public async Task LoadedEventRefreshesPropertiesForEncodedModelId()
    {
        const string id = "org/model&model=beta#fragment+%2F";
        using Context context = new();
        context.Initial.Data[0].Id = id;
        Uri? propertyRequest = null;
        context.BeforeRequest = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/props" && request.RequestUri.Query.Length != 0)
            {
                propertyRequest = request.RequestUri;
            }

            return Task.CompletedTask;
        };
        context.Properties = (requestedId, _) => Task.FromResult(JsonResponse(requestedId == id
            ? "{\"total_slots\":4,\"model_ftype\":\"target\"}"
            : "{\"total_slots\":7,\"model_ftype\":\"other\"}"));
        await using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models.Single(candidate => candidate.Id == id);
        Model beta = server.Models.Single(candidate => candidate.Id == "beta");

        Task load = model.LoadAsync();
        context.Streams[0].Lifecycle(id, "loaded");
        await load.WaitAsync(Watchdog);

        Assert.AreEqual(id, model.Id);
        Assert.AreEqual(ModelStatus.Loaded, model.Status);
        Assert.AreEqual(4, model.TotalSlots);
        Assert.AreEqual("target", model.FType);
        Assert.AreEqual(ModelStatus.Unloaded, beta.Status);
        Assert.IsNull(beta.SamplingSettings);
        Assert.AreEqual(1, context.PropertyRequests);
        Assert.IsNotNull(propertyRequest);
        Assert.AreEqual("?model=org%2Fmodel%26model%3Dbeta%23fragment%2B%252F", propertyRequest.Query);
        Assert.AreEqual(string.Empty, propertyRequest.Fragment);
        Assert.AreEqual(id, Uri.UnescapeDataString(propertyRequest.Query[7..]));
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConnectionAwaitsStreamAcquisitionAndCanCancelIt(bool cancel)
    {
        using Context context = new();
        using CancellationTokenSource cancellation = new();
        DeferredStreamContent content = new();
        context.Open = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        Task<LLamaServer> connecting = context.ConnectAsync(cancellation.Token);
        await content.Started.Task.WaitAsync(Watchdog);
        Assert.IsFalse(connecting.IsCompleted);
        if (cancel)
        {
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => connecting.WaitAsync(Watchdog));
            Assert.IsTrue(content.Disposed);
        }
        else
        {
            ControlledEventStream stream = context.NewStream();
            content.Stream.SetResult(stream);
            using LLamaServer server = await connecting.WaitAsync(Watchdog);
            await stream.ReadStarted.Task.WaitAsync(Watchdog);
        }
    }

    [TestMethod]
    public async Task InitialHttpFailureDisposesResponseAndLeavesSuppliedClientUsable()
    {
        using Context context = new();
        ControlledEventStream stream = context.NewStream();
        stream.Complete();
        context.Open = (_, _) => Task.FromResult(StreamResponse(stream, HttpStatusCode.ServiceUnavailable));

        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => context.ConnectAsync());

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.IsTrue(stream.Disposed);
        Assert.AreEqual(1, context.OpenCount);
        using HttpResponseMessage response = await context.HttpClient.GetAsync("http://localhost/props");
        Assert.IsTrue(response.IsSuccessStatusCode);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
    }

    [TestMethod]
    [DataRow("/props")]
    [DataRow("/models")]
    [DataRow("/models/sse")]
    public async Task ConnectionCancellationReachesEveryInitializationRequest(string endpoint)
    {
        using Context context = new();
        using CancellationTokenSource cancellation = new();
        TaskCompletionSource started = NewSignal();
        context.BeforeRequest = async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == endpoint)
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
        };

        Task<LLamaServer> connecting = context.ConnectAsync(cancellation.Token);
        await started.Task.WaitAsync(Watchdog);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => connecting.WaitAsync(Watchdog));
        Assert.AreEqual(0, context.Clock.ActiveTimers);
    }

    [TestMethod]
    public async Task PreCancelledConnectionSendsNoRequests()
    {
        using Context context = new();
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => context.ConnectAsync(cancellation.Token));
        Assert.AreEqual(0, context.RequestCount);
    }

    [TestMethod]
    public async Task SuccessfulConnectionDetachesInitializationCancellation()
    {
        using Context context = new();
        using CancellationTokenSource cancellation = new();
        using LLamaServer server = await context.ConnectAsync(cancellation.Token);
        cancellation.Cancel();
        Task load = server.Models[0].LoadAsync();
        context.Streams[0].Lifecycle("alpha", "loaded");
        await load.WaitAsync(Watchdog);
        Assert.AreEqual(ModelStatus.Loaded, server.Models[0].Status);
        Assert.IsFalse(server.EventProcessingTask.IsCompleted);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(false, true)]
    public async Task ReconnectReconcilesMissedCompletionWithoutReplayingRequest(bool load, bool transportFailure)
    {
        using Context context = new();
        context.Initial = Models(load ? "unloaded" : "loaded");
        context.Snapshot = _ => Task.FromResult(Models(load ? "loaded" : "unloaded"));
        TaskCompletionSource<HttpResponseMessage> properties = NewCompletion<HttpResponseMessage>();
        context.Properties = (_, token) => properties.Task.WaitAsync(token);
        using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        Task operation = load ? model.LoadAsync() : model.UnloadAsync();
        context.Streams[0].Complete(transportFailure ? new IOException("transport failed") : null);
        await AdvanceRetryAsync(context, 0);
        await UntilAsync(() => context.ModelRequests == 3);
        Assert.AreSame(model, server.Models[0]);
        Assert.AreEqual(1, context.OperationRequests);
        if (load)
        {
            await UntilAsync(() => context.PropertyRequests == 1);
            Assert.AreEqual(ModelStatus.Loading, model.Status);
            Assert.IsFalse(operation.IsCompleted);
            properties.SetResult(JsonResponse("{\"total_slots\":7}"));
        }

        await operation.WaitAsync(Watchdog);
        Assert.AreEqual(load ? ModelStatus.Loaded : ModelStatus.Unloaded, model.Status);
        Assert.AreEqual(load ? 7 : 0, model.TotalSlots);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    [DataRow(false, true)]
    public async Task FatalRecoveryFailsActiveQueuedAndFutureDefaultTokenOperations(bool load, bool duringHttp)
    {
        using Context context = new();
        context.Initial = Models(load ? "unloaded" : "loaded");
        context.Open = (index, _) => Task.FromResult(index == 1
            ? StreamResponse(context.NewStream())
            : JsonResponse("{}", HttpStatusCode.Unauthorized));
        if (duringHttp)
        {
            context.Operation = token => NewCompletion<HttpResponseMessage>().Task.WaitAsync(token);
        }

        using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        Task active = load ? model.LoadAsync() : model.UnloadAsync();
        Task queued = load ? model.UnloadAsync() : model.LoadAsync();
        Assert.AreEqual(1, context.OperationRequests);
        context.Streams[0].Complete();
        await AdvanceRetryAsync(context, 0);
        await server.EventProcessingTask.WaitAsync(Watchdog);
        HttpRequestException failure = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => active.WaitAsync(Watchdog));
        Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<HttpRequestException>(() => queued.WaitAsync(Watchdog)));
        Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<HttpRequestException>(() => model.LoadAsync()));
        Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<HttpRequestException>(() => model.UnloadAsync()));
        Assert.AreEqual(HttpStatusCode.Unauthorized, failure.StatusCode);
        StringAssert.Contains(failure.StackTrace!, "OpenServerEventsAsync");
        Assert.AreEqual(1, context.OperationRequests);
        Assert.AreEqual(2, context.OpenCount);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
    }

    [TestMethod]
    public async Task ShortLivedStreamsExhaustFiveAttemptsAndFailOperations()
    {
        using Context context = new();
        context.Snapshot = _ => Task.FromResult(Models("loading"));
        using LLamaServer server = await context.ConnectAsync();
        Task active = server.Models[0].LoadAsync();
        Task queued = server.Models[0].UnloadAsync();
        for (int retry = 0; retry < 5; retry++)
        {
            context.Streams[retry].Complete();
            await AdvanceRetryAsync(context, retry);
            await UntilAsync(() => context.Streams.Count == retry + 2);
            await context.Streams[retry + 1].ReadStarted.Task.WaitAsync(Watchdog);
        }

        context.Streams[5].Complete();
        await server.EventProcessingTask.WaitAsync(Watchdog);
        IOException failure = await Assert.ThrowsExactlyAsync<IOException>(() => active.WaitAsync(Watchdog));
        StringAssert.Contains(failure.Message, "SSE stream ended");
        StringAssert.Contains(failure.StackTrace!, "RunEventSessionAsync");
        Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<IOException>(() => queued.WaitAsync(Watchdog)));
        Assert.AreSame(failure, await Assert.ThrowsExactlyAsync<IOException>(() => server.Models[0].LoadAsync()));
        Assert.AreEqual(6, context.OpenCount);
        Assert.AreEqual(1, context.OperationRequests);
    }

    [TestMethod]
    public async Task ThirtyHealthySecondsResetTheRetryBudget()
    {
        using Context context = new();
        using LLamaServer server = await context.ConnectAsync();
        for (int retry = 0; retry < 5; retry++)
        {
            context.Streams[retry].Complete();
            await AdvanceRetryAsync(context, retry);
            await UntilAsync(() => context.ModelRequests == retry + 3 && context.Clock.ActiveTimers == 0);
        }

        context.Clock.Advance(TimeSpan.FromSeconds(30));
        context.Streams[5].Complete();
        await AdvanceRetryAsync(context, 0);
        await UntilAsync(() => context.OpenCount == 7);
        Assert.IsFalse(server.EventProcessingTask.IsCompleted);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    public async Task CleanupTimeDoesNotCountAsHealthyStreaming()
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> properties = NewCompletion<HttpResponseMessage>();
        context.Properties = (_, _) => properties.Task;
        using LLamaServer server = await context.ConnectAsync();
        context.Streams[0].Complete();
        await AdvanceRetryAsync(context, 0);
        await UntilAsync(() => context.ModelRequests == 3 && context.Clock.ActiveTimers == 0);
        context.Streams[1].Lifecycle("alpha", "loaded");
        await UntilAsync(() => context.PropertyRequests == 1);
        context.Clock.Advance(TimeSpan.FromSeconds(29));
        context.Streams[1].Complete();
        await UntilAsync(() => context.Streams[1].Disposed);
        context.Clock.Advance(TimeSpan.FromSeconds(2));
        properties.SetResult(JsonResponse("{}"));
        await UntilAsync(() => context.Clock.NextDelay == context.Timing.RetryDelays[1]);
        Assert.IsFalse(server.EventProcessingTask.IsCompleted);
    }

    [TestMethod]
    public async Task EstablishmentAndReconciliationShareOneTenSecondDeadline()
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> reopen = NewCompletion<HttpResponseMessage>();
        context.Open = (index, token) => index == 1
            ? Task.FromResult(StreamResponse(context.NewStream()))
            : reopen.Task.WaitAsync(token);
        context.Snapshot = token => NewCompletion<ModelsResponseDto>().Task.WaitAsync(token);
        using LLamaServer server = await context.ConnectAsync();
        context.Streams[0].Complete();
        await AdvanceRetryAsync(context, 0);
        await UntilAsync(() => context.OpenCount == 2 && context.Clock.NextDelay == TimeSpan.FromSeconds(10));
        context.Clock.Advance(TimeSpan.FromSeconds(7));
        reopen.SetResult(StreamResponse(context.NewStream()));
        await UntilAsync(() => context.ModelRequests == 3);
        Assert.AreEqual(TimeSpan.FromSeconds(3), context.Clock.NextDelay);
        context.Clock.Advance(TimeSpan.FromSeconds(3));
        await UntilAsync(() => context.Clock.NextDelay == context.Timing.RetryDelays[1]);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.RequestTimeout)]
    [DataRow(HttpStatusCode.TooManyRequests)]
    [DataRow(HttpStatusCode.InternalServerError)]
    [DataRow(HttpStatusCode.ServiceUnavailable)]
    public async Task TransientHttpResponsesConsumeAnAttemptAndRetry(HttpStatusCode status)
    {
        using Context context = new();
        context.Open = (index, _) => Task.FromResult(index == 2
            ? JsonResponse("{}", status)
            : StreamResponse(context.NewStream()));
        using LLamaServer server = await context.ConnectAsync();
        context.Streams[0].Complete();
        await AdvanceRetryAsync(context, 0);
        await AdvanceRetryAsync(context, 1);
        await UntilAsync(() => context.OpenCount == 3 && context.ModelRequests == 3);
        Assert.IsFalse(server.EventProcessingTask.IsCompleted);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TenSecondDeadlineBoundsEstablishmentAndReconciliation(bool reconciliation)
    {
        using Context context = new();
        if (reconciliation)
        {
            context.Snapshot = token => NewCompletion<ModelsResponseDto>().Task.WaitAsync(token);
        }
        else
        {
            context.Open = (index, token) => index == 1
                ? Task.FromResult(StreamResponse(context.NewStream()))
                : NewCompletion<HttpResponseMessage>().Task.WaitAsync(token);
        }

        using LLamaServer server = await context.ConnectAsync();
        Task pending = server.Models[0].LoadAsync();
        context.Streams[0].Complete();
        await AdvanceRetryAsync(context, 0);
        await UntilAsync(() => context.Clock.NextDelay == TimeSpan.FromSeconds(10));
        context.Clock.Advance(TimeSpan.FromSeconds(10));
        await UntilAsync(() => context.Clock.NextDelay == context.Timing.RetryDelays[1]);
        Assert.IsFalse(pending.IsCompleted);
        Assert.AreEqual(ModelStatus.Unknown, server.Models[0].Status);

        // Finish with a fatal response so the pending default-token operation is observed.
        context.Open = (_, _) => Task.FromResult(JsonResponse("{}", HttpStatusCode.Forbidden));
        await AdvanceRetryAsync(context, 1);
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => pending.WaitAsync(Watchdog));
    }

    [TestMethod]
    public async Task UnexpectedReaderExceptionIsTerminalAndObserved()
    {
        using Context context = new();
        using LLamaServer server = await context.ConnectAsync();
        Task load = server.Models[0].LoadAsync();
        InvalidOperationException cause = new("reader bug");
        context.Streams[0].Complete(cause);
        InvalidOperationException failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => load.WaitAsync(Watchdog));
        await server.EventProcessingTask.WaitAsync(Watchdog);
        Assert.AreSame(cause, failure);
        Assert.AreEqual(1, context.OpenCount);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.BadRequest)]
    [DataRow(HttpStatusCode.Forbidden)]
    [DataRow(HttpStatusCode.NotFound)]
    public async Task FatalHttpFailuresStopRecoveryForAllModels(HttpStatusCode status)
    {
        using Context context = new();
        context.Open = (index, _) => Task.FromResult(index == 1
            ? StreamResponse(context.NewStream())
            : JsonResponse("{}", status));
        using LLamaServer server = await context.ConnectAsync();
        Task[] operations =
        [
            server.Models[0].LoadAsync(), server.Models[0].UnloadAsync(),
            server.Models[1].LoadAsync(), server.Models[1].UnloadAsync()
        ];
        context.Streams[0].Complete();
        await AdvanceRetryAsync(context, 0);
        foreach (Task operation in operations)
        {
            HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => operation.WaitAsync(Watchdog));
            Assert.AreEqual(status, error.StatusCode);
        }

        await server.EventProcessingTask.WaitAsync(Watchdog);
        Assert.AreEqual(2, context.OperationRequests);
        Assert.AreEqual(2, context.OpenCount);
        Assert.IsNotNull(server.EventFailure);
    }

    [TestMethod]
    public async Task ReconciliationHttpFailureIsSupervisedAndTerminal()
    {
        using Context context = new();
        context.Snapshot = _ => ThrowSnapshotFailure();
        using LLamaServer server = await context.ConnectAsync();
        Task load = server.Models[0].LoadAsync();
        context.Streams[0].Complete();
        await AdvanceRetryAsync(context, 0);
        HttpRequestException failure = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => load.WaitAsync(Watchdog));
        Assert.AreEqual(HttpStatusCode.Forbidden, failure.StatusCode);
        StringAssert.Contains(failure.StackTrace!, nameof(ThrowSnapshotFailure));
        await server.EventProcessingTask.WaitAsync(Watchdog);
        Assert.AreEqual(2, context.OpenCount);
        Assert.IsTrue(context.Streams[1].Disposed);
    }

    [TestMethod]
    public async Task TerminalFailureRetainsItsCauseWhenInterruptedHttpThrowsTransportError()
    {
        using Context context = new();
        context.Operation = async token =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
                throw new IOException("interrupted request");
            }

            return JsonResponse("{}");
        };
        context.Open = (index, _) => Task.FromResult(index == 1
            ? StreamResponse(context.NewStream())
            : JsonResponse("{}", HttpStatusCode.Forbidden));
        using LLamaServer server = await context.ConnectAsync();
        Task load = server.Models[0].LoadAsync();
        context.Streams[0].Complete();
        await AdvanceRetryAsync(context, 0);
        HttpRequestException failure = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => load.WaitAsync(Watchdog));
        Assert.AreEqual(HttpStatusCode.Forbidden, failure.StatusCode);
    }

    [TestMethod]
    public async Task MalformedAndUnfamiliarEventsAllowValidNotificationsAndCoalesceReconciliation()
    {
        using Context context = new();
        context.Initial = Models("loaded");
        TaskCompletionSource<ModelsResponseDto> snapshot = NewCompletion<ModelsResponseDto>();
        context.Snapshot = token => snapshot.Task.WaitAsync(token);
        using LLamaServer server = await context.ConnectAsync();
        int initialPropertyRequests = context.PropertyRequests;
        Task unload = server.Models[0].UnloadAsync();
        ControlledEventStream stream = context.Streams[0];
        stream.Publish("{");
        await UntilAsync(() => context.ModelRequests == 3);
        stream.Publish("null");
        stream.Publish("{\"event\":42}");
        stream.Lifecycle("unfamiliar", "loaded");
        stream.Lifecycle("alpha", "unloaded");
        await unload.WaitAsync(Watchdog);
        Assert.AreEqual(initialPropertyRequests, context.PropertyRequests);
        Assert.AreEqual(3, context.ModelRequests);
        snapshot.SetResult(Models("loading"));
        await UntilAsync(() => context.ModelRequests == 4);
        Assert.IsFalse(server.EventProcessingTask.IsCompleted);
    }

    [TestMethod]
    public async Task WithheldRefreshDoesNotBlockOtherModels()
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> alphaProperties = NewCompletion<HttpResponseMessage>();
        context.Properties = (id, token) => id == "alpha"
            ? alphaProperties.Task.WaitAsync(token)
            : Task.FromResult(JsonResponse("{}"));
        using LLamaServer server = await context.ConnectAsync();
        Task alpha = server.Models[0].LoadAsync();
        Task beta = server.Models[1].LoadAsync();
        context.Streams[0].Lifecycle("alpha", "loaded");
        await UntilAsync(() => context.PropertyRequests == 1);
        context.Streams[0].Lifecycle("beta", "loaded");
        await beta.WaitAsync(Watchdog);
        Assert.IsFalse(alpha.IsCompleted);
        alphaProperties.SetResult(JsonResponse("{}"));
        await alpha.WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RefreshFailureAndTimeoutFailOnlyAffectedLoad(bool timeout)
    {
        using Context context = new();
        context.Initial.Data[1].Status.Value = "loaded";
        TaskCompletionSource<HttpResponseMessage> alphaProperties = NewCompletion<HttpResponseMessage>();
        context.Properties = (id, token) => id == "alpha"
            ? alphaProperties.Task.WaitAsync(token)
            : Task.FromResult(JsonResponse("{}"));
        using LLamaServer server = await context.ConnectAsync();
        int initialPropertyRequests = context.PropertyRequests;
        Task alpha = server.Models[0].LoadAsync();
        Task beta = server.Models[1].UnloadAsync();
        context.Streams[0].Publish("""
                                   {"model":"alpha","event":"model_status","data":{"status":"loaded","info":{
                                   "id":"alpha","aliases":[],"tags":[],"object":"model","created":0,"owned_by":"test",
                                   "architecture":{},"meta":{"vocab_type":1,"n_vocab":32000,"n_ctx":4096,"n_ctx_train":8192,
                                   "n_embd":1024,"n_params":1000000,"size":2000000,"ftype":"known"}}}}
                                   """);
        await UntilAsync(() => context.PropertyRequests == initialPropertyRequests + 1);
        if (timeout)
        {
            context.Clock.Advance(TimeSpan.FromSeconds(10));
        }
        else
        {
            alphaProperties.SetResult(JsonResponse("{}", HttpStatusCode.ServiceUnavailable));
        }

        if (timeout)
        {
            TimeoutException error = await Assert.ThrowsExactlyAsync<TimeoutException>(() => alpha.WaitAsync(Watchdog));
            StringAssert.Contains(error.StackTrace!, "WithDeadlineAsync");
        }
        else
        {
            HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => alpha.WaitAsync(Watchdog));
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, error.StatusCode);
            StringAssert.Contains(error.StackTrace!, "SendWithResponseAsync");
        }

        Assert.AreEqual(ModelStatus.Unknown, server.Models[0].Status);
        Assert.AreEqual("known", server.Models[0].FType);
        Assert.IsFalse(beta.IsCompleted);
        context.Streams[0].Lifecycle("beta", "unloaded");
        await beta.WaitAsync(Watchdog);
        context.Properties = (_, _) => Task.FromResult(JsonResponse("{}"));
        Task next = server.Models[0].LoadAsync();
        context.Streams[0].Lifecycle("alpha", "loaded");
        await next.WaitAsync(Watchdog);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SupersededRefreshCannotApplyPropertiesOrFailNewOperation(bool fail)
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> stale = NewCompletion<HttpResponseMessage>();

        // Deliberately ignore cancellation to simulate a response racing supersession.
        context.Properties = (_, _) => stale.Task;
        using LLamaServer server = await context.ConnectAsync();
        using CancellationTokenSource caller = new();
        Task first = server.Models[0].LoadAsync(caller.Token);
        context.Streams[0].Lifecycle("alpha", "loaded");
        await UntilAsync(() => context.PropertyRequests == 1);
        caller.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);
        context.Streams[0].Lifecycle("alpha", "unloaded");
        await UntilAsync(() => server.Models[0].Status == ModelStatus.Unloaded);
        Task next = server.Models[0].LoadAsync();
        TaskCompletionSource<HttpResponseMessage> nextProperties = NewCompletion<HttpResponseMessage>();
        context.Properties = (_, token) => nextProperties.Task.WaitAsync(token);
        context.Streams[0].Lifecycle("alpha", "loaded");
        await UntilAsync(() => context.PropertyRequests == 2);
        stale.SetResult(JsonResponse("{\"total_slots\":1}", fail ? HttpStatusCode.InternalServerError : HttpStatusCode.OK));
        await UntilAsync(() => context.Clock.ActiveTimers == 1);
        Assert.IsFalse(next.IsCompleted);
        Assert.AreEqual(ModelStatus.Loading, server.Models[0].Status);
        Assert.AreEqual(0, server.Models[0].TotalSlots);
        nextProperties.SetResult(JsonResponse("{\"total_slots\":9}"));
        await next.WaitAsync(Watchdog);
        await UntilAsync(() => context.Clock.ActiveTimers == 0);
        Assert.AreEqual(ModelStatus.Loaded, server.Models[0].Status);
        Assert.AreEqual(9, server.Models[0].TotalSlots);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    public async Task ReconciliationSnapshotCannotOverwriteNewerEvent()
    {
        using Context context = new();
        TaskCompletionSource<ModelsResponseDto> snapshot = NewCompletion<ModelsResponseDto>();
        context.Snapshot = token => snapshot.Task.WaitAsync(token);
        using LLamaServer server = await context.ConnectAsync();
        context.Streams[0].Complete();
        await AdvanceRetryAsync(context, 0);
        await UntilAsync(() => context.ModelRequests == 3);
        Task load = server.Models[0].LoadAsync();
        context.Streams[1].Lifecycle("alpha", "loaded");
        await load.WaitAsync(Watchdog);
        snapshot.SetResult(Models("unloaded"));
        await UntilAsync(() => context.Clock.ActiveTimers == 0);
        Assert.AreEqual(ModelStatus.Loaded, server.Models[0].Status);
        Assert.AreEqual(1, context.PropertyRequests);
    }

    [TestMethod]
    public async Task MissingKnownModelFailsItsPendingOperationAndRemovesItFromRegistry()
    {
        using Context context = new();
        context.Snapshot = _ => Task.FromResult(new ModelsResponseDto());
        using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        Task load = model.LoadAsync();
        context.Streams[0].Complete();
        await AdvanceRetryAsync(context, 0);
        InvalidOperationException failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => load.WaitAsync(Watchdog));
        StringAssert.Contains(failure.Message, "no longer listed");
        Assert.AreEqual(ModelStatus.Unknown, model.Status);
        Assert.AreEqual(0, server.Models.Count);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => model.LoadAsync());
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisposalStopsRecoveryAndRefreshTasks(bool refresh)
    {
        using Context context = new();
        TaskCompletionSource canceled = NewSignal();
        context.Properties = async (_, token) =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                canceled.TrySetResult();
            }

            return JsonResponse("{}");
        };
        LLamaServer server = await context.ConnectAsync();
        if (refresh)
        {
            context.Streams[0].Lifecycle("alpha", "loaded");
            await UntilAsync(() => context.PropertyRequests == 1);
        }
        else
        {
            context.Streams[0].Complete();
            await UntilAsync(() => context.Clock.NextDelay == context.Timing.RetryDelays[0]);
        }

        server.Dispose();
        await server.EventProcessingTask.WaitAsync(Watchdog);
        if (refresh)
        {
            await canceled.Task.WaitAsync(Watchdog);
        }

        context.Clock.Advance(TimeSpan.FromSeconds(60));
        Assert.AreEqual(1, context.OpenCount);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
        Assert.IsTrue(context.Streams[0].Disposed);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    public async Task DisposalCancelsReconnectEstablishment()
    {
        using Context context = new();
        TaskCompletionSource canceled = NewSignal();
        context.Open = async (index, token) =>
        {
            if (index == 1)
            {
                return StreamResponse(context.NewStream());
            }

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                canceled.TrySetResult();
            }

            return JsonResponse("{}");
        };
        LLamaServer server = await context.ConnectAsync();
        context.Streams[0].Complete();
        await AdvanceRetryAsync(context, 0);
        await UntilAsync(() => context.OpenCount == 2);
        server.Dispose();
        await server.EventProcessingTask.WaitAsync(Watchdog);
        await canceled.Task.WaitAsync(Watchdog);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
        Assert.IsNull(server.EventFailure);
    }

    private static async Task AdvanceRetryAsync(Context context, int retry)
    {
        await UntilAsync(() => context.Clock.NextDelay == context.Timing.RetryDelays[retry]);
        context.Clock.Advance(context.Timing.RetryDelays[retry]);
    }

    private static async Task UntilAsync(Func<bool> predicate)
    {
        using CancellationTokenSource watchdog = new(Watchdog);
        while (!predicate())
        {
            await Task.Delay(1, watchdog.Token);
        }
    }

    private static TaskCompletionSource<T> NewCompletion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Task<ModelsResponseDto> ThrowSnapshotFailure()
        => throw new HttpRequestException("snapshot forbidden", null, HttpStatusCode.Forbidden);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ModelsResponseDto Models(string alphaStatus = "unloaded") => new()
    {
        Data =
        [
            new ModelDto { Id = "alpha", Status = new ModelStatusDto { Value = alphaStatus } },
            new ModelDto { Id = "beta", Status = new ModelStatusDto { Value = "unloaded" } }
        ]
    };

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json) };

    private static HttpResponseMessage StreamResponse(ControlledEventStream stream, HttpStatusCode status = HttpStatusCode.OK)
    {
        HttpResponseMessage response = new(status) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return response;
    }

    private sealed class Context : IDisposable
    {
        private readonly List<ControlledEventStream> streams = [];
        private int requestCount, openCount, modelRequests, propertyRequests, operationRequests;

        public Context()
        {
            this.Timing = new SseTiming { TimeProvider = this.Clock };
            this.Open = (_, _) => Task.FromResult(StreamResponse(this.NewStream()));
            this.HttpClient = new HttpClient(new TestHttpMessageHandler(async (request, token) =>
            {
                Interlocked.Increment(ref this.requestCount);
                await this.BeforeRequest(request, token);
                switch (request.RequestUri!.AbsolutePath)
                {
                    case "/props" when request.RequestUri.Query.Length == 0:
                        return JsonResponse(this.RouterMode ? "{\"role\":\"router\"}" : "{}");
                    case "/models":
                        int index = Interlocked.Increment(ref this.modelRequests);
                        return JsonResponse(JsonSerializer.Serialize(index == 1 ? this.Initial :
                            index == 2 ? await (this.InitialSnapshot?.Invoke(token) ?? Task.FromResult(this.Initial)) :
                            await this.Snapshot(token)));
                    case "/models/sse":
                        return await this.Open(Interlocked.Increment(ref this.openCount), token);
                    case "/props":
                        Interlocked.Increment(ref this.propertyRequests);
                        return this.OpenCount == 0
                            ? await (this.InitialProperties?.Invoke(token) ?? Task.FromResult(JsonResponse("{}")))
                            : await this.Properties(Uri.UnescapeDataString(request.RequestUri.Query[7..]), token);
                    case "/models/load":
                    case "/models/unload":
                        Interlocked.Increment(ref this.operationRequests);
                        return await this.Operation(token);
                    default: throw new AssertFailedException($"Unexpected request: {request.RequestUri}");
                }
            }));
        }

        public ManualTimeProvider Clock { get; } = new();
        public SseTiming Timing { get; }
        public HttpClient HttpClient { get; }
        public ModelsResponseDto Initial { get; set; } = Models();
        public bool RouterMode { get; set; } = true;
        public Func<CancellationToken, Task<ModelsResponseDto>>? InitialSnapshot { get; set; }
        public bool WaitForInitialReconciliation { get; set; } = true;
        public Func<CancellationToken, Task<ModelsResponseDto>> Snapshot { get; set; } = _ => Task.FromResult(Models());
        public Func<int, CancellationToken, Task<HttpResponseMessage>> Open { get; set; }
        public Func<string, CancellationToken, Task<HttpResponseMessage>> Properties { get; set; } = (_, _) => Task.FromResult(JsonResponse("{}"));
        public Func<CancellationToken, Task<HttpResponseMessage>>? InitialProperties { get; set; }
        public Func<CancellationToken, Task<HttpResponseMessage>> Operation { get; set; } = _ => Task.FromResult(JsonResponse("{\"success\":true}"));
        public Func<HttpRequestMessage, CancellationToken, Task> BeforeRequest { get; set; } = (_, _) => Task.CompletedTask;
        public int RequestCount => Volatile.Read(ref this.requestCount);
        public int OpenCount => Volatile.Read(ref this.openCount);
        public int ModelRequests => Volatile.Read(ref this.modelRequests);
        public int PropertyRequests => Volatile.Read(ref this.propertyRequests);
        public int OperationRequests => Volatile.Read(ref this.operationRequests);

        public IReadOnlyList<ControlledEventStream> Streams
        {
            get
            {
                lock (this.streams)
                {
                    return this.streams.ToArray();
                }
            }
        }

        public void Dispose() => this.HttpClient.Dispose();

        public ControlledEventStream NewStream()
        {
            ControlledEventStream stream = new();
            lock (this.streams)
            {
                this.streams.Add(stream);
            }

            return stream;
        }

        public async Task<LLamaServer> ConnectAsync(CancellationToken token = default)
        {
            LLamaServer server = await LLamaServer.ConnectAsync(new Uri("http://localhost/"), this.HttpClient, this.Timing, token).WaitAsync(Watchdog);
            if (this.WaitForInitialReconciliation)
            {
                await UntilAsync(() => this.ModelRequests >= 2 && this.Clock.ActiveTimers == 0);
            }

            return server;
        }
    }

    private sealed class DeferredStreamContent : HttpContent
    {
        public TaskCompletionSource Started { get; } = NewSignal();
        public TaskCompletionSource<Stream> Stream { get; } = NewCompletion<Stream>();
        public bool Disposed { get; private set; }

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            this.Started.TrySetResult();
            return this.Stream.Task.WaitAsync(cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            this.Disposed = true;
            base.Dispose(disposing);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}