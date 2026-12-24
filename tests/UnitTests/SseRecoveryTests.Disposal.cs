using System.Diagnostics;
using System.Net;
using System.Reflection;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.Embeddings;
using LLamaServerClient.Reranking;
using LLamaServerClient.Server;
using LLamaServerClient.Transport;

namespace UnitTests;

public sealed partial class SseRecoveryTests
{
    [TestMethod]
    [DataRow(true, false, false)]
    [DataRow(false, false, false)]
    [DataRow(true, true, false)]
    [DataRow(false, true, false)]
    [DataRow(true, false, true)]
    [DataRow(false, false, true)]
    [DataRow(true, true, true)]
    [DataRow(false, true, true)]
    public async Task DisposalCancelsActiveAndQueuedDefaultTokenOperations(bool load, bool duringHttp, bool asynchronous)
    {
        using Context context = new();
        context.Initial = Models(load ? "unloaded" : "loaded");
        if (duringHttp)
        {
            context.Operation = token => NewCompletion<HttpResponseMessage>().Task.WaitAsync(token);
        }

        await using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        Task active = load ? model.LoadAsync() : model.UnloadAsync();
        Task queued = load ? model.UnloadAsync() : model.LoadAsync();
        Assert.IsFalse(active.IsCompleted);
        Assert.IsFalse(queued.IsCompleted);
        Assert.AreEqual(1, context.OperationRequests);

        Task shutdown = await StartDisposalAsync(server, asynchronous);
        await AssertDisposedOperationsAsync(model);
        await Assert.ThrowsAsync<OperationCanceledException>(() => active.WaitAsync(Watchdog));
        await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(Watchdog));
        await shutdown.WaitAsync(Watchdog);
        await server.DisposeAsync().AsTask().WaitAsync(Watchdog);

        Assert.AreEqual(1, context.OperationRequests);
        Assert.IsTrue(server.EventProcessingTask.IsCompletedSuccessfully);
        Assert.IsTrue(context.Streams[0].Disposed);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
        Assert.IsNull(server.EventFailure);
        using HttpResponseMessage response = await context.HttpClient.GetAsync("http://localhost/props");
        Assert.IsTrue(response.IsSuccessStatusCode);
    }

    [TestMethod]
    [DataRow(true, false, "io")]
    [DataRow(false, false, "io")]
    [DataRow(true, true, "io")]
    [DataRow(false, true, "io")]
    [DataRow(true, false, "http")]
    [DataRow(false, false, "http")]
    [DataRow(true, true, "http")]
    [DataRow(false, true, "http")]
    [DataRow(true, false, "disposed")]
    [DataRow(false, false, "disposed")]
    [DataRow(true, true, "disposed")]
    [DataRow(false, true, "disposed")]
    public async Task ShutdownNormalizesInterruptedOperationErrors(bool load, bool asynchronous, string kind)
    {
        using Context context = new();
        context.Initial = Models(load ? "unloaded" : "loaded");
        context.Operation = async token =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
                throw kind switch
                {
                    "io" => new IOException("interrupted request"),
                    "http" => new HttpRequestException("interrupted request"),
                    _ => (Exception)new ObjectDisposedException("request")
                };
            }

            return JsonResponse("{}");
        };
        await using LLamaServer server = await context.ConnectAsync();
        Task operation = load ? server.Models[0].LoadAsync() : server.Models[0].UnloadAsync();
        Task shutdown = await StartDisposalAsync(server, asynchronous);
        await Assert.ThrowsAsync<OperationCanceledException>(() => operation.WaitAsync(Watchdog));
        await shutdown.WaitAsync(Watchdog);
        await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MixedDisposalCallsShareShutdownAndAwaitReaderCleanup(bool asynchronous)
    {
        using Context context = new();
        TaskCompletionSource release = NewSignal();
        ControlledEventStream stream = context.NewStream();
        stream.CancellationCleanup = release.Task;
        DisposalTrackingStreamContent content = new(stream);
        context.Open = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        await using LLamaServer server = await context.ConnectAsync();
        await stream.ReadStarted.Task.WaitAsync(Watchdog);
        try
        {
            Task first = await StartDisposalAsync(server, asynchronous);
            await stream.CancellationObserved.Task.WaitAsync(Watchdog);
            Assert.AreEqual(!asynchronous, first.IsCompleted);
            Task shared = server.DisposeAsync().AsTask();
            Assert.IsFalse(shared.IsCompleted);
            Assert.IsFalse(server.EventProcessingTask.IsCompleted);

            TaskCompletionSource start = NewSignal();
            Task<Task>[] calls = Enumerable.Range(0, 8).Select(index => Task.Run(async () =>
            {
                await start.Task;
                return await StartDisposalAsync(server, index % 2 == 0);
            })).ToArray();
            start.SetResult();
            Task[] shutdowns = await Task.WhenAll(calls).WaitAsync(Watchdog);
            for (int index = 0; index < shutdowns.Length; index++)
            {
                if (index % 2 == 0)
                {
                    Assert.AreSame(shared, shutdowns[index]);
                }
                else
                {
                    Assert.IsTrue(shutdowns[index].IsCompletedSuccessfully);
                }
            }

            await AssertDisposedOperationsAsync(server.Models[0]);
            release.SetResult();
            await Task.WhenAll(shutdowns.Append(first).Append(shared)).WaitAsync(Watchdog);
            server.Dispose();
            Assert.AreSame(shared, server.DisposeAsync().AsTask());
            Assert.AreEqual(1, content.DisposeCount);
            Assert.AreEqual(1, context.OpenCount);
            Assert.AreEqual(0, context.OperationRequests);
            Assert.AreEqual(0, context.Clock.ActiveTimers);
            Assert.IsTrue(server.EventProcessingTask.IsCompletedSuccessfully);
            Assert.IsNull(server.EventFailure);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task DisposalAwaitsReconciliationAndPropertyRefreshCleanup(bool reconcile, bool asynchronous)
    {
        using Context context = new();
        TaskCompletionSource started = NewSignal();
        TaskCompletionSource canceled = NewSignal();
        TaskCompletionSource release = NewSignal();

        async Task WaitForCleanupAsync(CancellationToken token)
        {
            using CancellationTokenRegistration registration = token.Register(() => canceled.TrySetResult());
            started.TrySetResult();

            // Ignore cancellation until cleanup is released, as a slow HTTP handler might.
            await release.Task;
            token.ThrowIfCancellationRequested();
        }

        context.Snapshot = async token =>
        {
            await WaitForCleanupAsync(token);
            return Models();
        };
        context.Properties = async (_, token) =>
        {
            await WaitForCleanupAsync(token);
            return JsonResponse("{}");
        };
        await using LLamaServer server = await context.ConnectAsync();
        try
        {
            if (reconcile)
            {
                context.Streams[0].Complete();
                await AdvanceRetryAsync(context, 0);
            }
            else
            {
                context.Streams[0].Lifecycle("alpha", "loaded");
            }

            await started.Task.WaitAsync(Watchdog);
            Task shutdown = await StartDisposalAsync(server, asynchronous);
            await canceled.Task.WaitAsync(Watchdog);
            await UntilAsync(() => context.Streams.All(stream => stream.Disposed));
            Assert.AreEqual(!asynchronous, shutdown.IsCompleted);
            Task shared = server.DisposeAsync().AsTask();
            Assert.IsFalse(shared.IsCompleted);
            Assert.IsFalse(server.EventProcessingTask.IsCompleted);
            release.SetResult();
            await Task.WhenAll(shutdown, shared).WaitAsync(Watchdog);
            int opens = context.OpenCount;
            context.Clock.Advance(TimeSpan.FromSeconds(60));
            Assert.AreEqual(opens, context.OpenCount);
            Assert.AreEqual(0, context.Clock.ActiveTimers);
            Assert.IsNull(server.EventFailure);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisposalAwaitsCancellationCallbacksWithoutBlockingInitiation(bool asynchronous)
    {
        using Context context = new();
        TaskCompletionSource started = NewSignal();
        TaskCompletionSource callbackStarted = NewSignal();
        TaskCompletionSource release = NewSignal();
        LLamaServer? server = null;
        Task? reentrantShutdown = null;
        context.Operation = async token =>
        {
            using CancellationTokenRegistration registration = token.Register(() =>
            {
                reentrantShutdown = server!.DisposeAsync().AsTask();
                callbackStarted.TrySetResult();
                Assert.IsTrue(release.Task.Wait(Watchdog));
            });
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return JsonResponse("{}");
        };
        await using LLamaServer connected = await context.ConnectAsync();
        server = connected;
        Task load = server.Models[0].LoadAsync();
        await started.Task.WaitAsync(Watchdog);
        try
        {
            Task first = await StartDisposalAsync(server, asynchronous);
            await callbackStarted.Task.WaitAsync(Watchdog);
            Assert.AreEqual(!asynchronous, first.IsCompleted);
            Task shared = server.DisposeAsync().AsTask();
            Assert.AreSame(shared, reentrantShutdown);
            Assert.IsFalse(shared.IsCompleted);
            release.SetResult();
            await Task.WhenAll(first, shared).WaitAsync(Watchdog);
            await Assert.ThrowsAsync<OperationCanceledException>(() => load.WaitAsync(Watchdog));
            Assert.IsNull(server.EventFailure);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestMethod]
    [DataRow("delay", false)]
    [DataRow("delay", true)]
    [DataRow("establishment", false)]
    [DataRow("establishment", true)]
    [DataRow("stream", false)]
    [DataRow("stream", true)]
    [DataRow("reconciliation", false)]
    [DataRow("reconciliation", true)]
    public async Task ShutdownInterruptionsStopRecoveryWithoutEventFailure(string stage, bool asynchronous)
    {
        using Context context = new();
        TaskCompletionSource started = NewSignal();

        async Task InterruptAsync(CancellationToken token)
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            catch (OperationCanceledException)
            {
                throw new ObjectDisposedException("interrupted HTTP request");
            }
        }

        DeferredStreamContent content = new();
        context.Open = async (index, token) =>
        {
            if (index == 1)
            {
                return StreamResponse(context.NewStream());
            }

            if (stage == "stream")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }

            if (stage == "establishment")
            {
                await InterruptAsync(token);
            }

            return StreamResponse(context.NewStream());
        };
        context.Snapshot = async token =>
        {
            await InterruptAsync(token);
            return Models();
        };
        await using LLamaServer server = await context.ConnectAsync();
        context.Streams[0].Complete();
        if (stage == "delay")
        {
            await UntilAsync(() => context.Clock.NextDelay == context.Timing.RetryDelays[0]);
        }
        else
        {
            await AdvanceRetryAsync(context, 0);
            if (stage == "stream")
            {
                await content.Started.Task.WaitAsync(Watchdog);
            }
            else
            {
                await started.Task.WaitAsync(Watchdog);
            }
        }

        Task shutdown = await StartDisposalAsync(server, asynchronous);
        await shutdown.WaitAsync(Watchdog);
        await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
        int opens = context.OpenCount;
        context.Clock.Advance(TimeSpan.FromSeconds(60));
        Assert.AreEqual(opens, context.OpenCount);
        Assert.IsTrue(context.Streams.All(stream => stream.Disposed));
        if (stage == "stream")
        {
            Assert.IsTrue(content.Disposed);
        }

        Assert.AreEqual(0, context.Clock.ActiveTimers);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow("/props", false)]
    [DataRow("/models", false)]
    [DataRow("/models/sse", false)]
    [DataRow("/props", true)]
    [DataRow("/models", true)]
    [DataRow("/models/sse", true)]
    public async Task InitializationFailureKeepsOriginalExceptionAfterShutdown(string endpoint, bool publicOverload)
    {
        using Context context = new();
        InvalidOperationException cause = new("initialization failed");
        context.BeforeRequest = (request, _) => request.RequestUri!.AbsolutePath == endpoint
            ? Task.FromException(cause)
            : Task.CompletedTask;
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            (publicOverload
                ? LLamaServer.ConnectAsync(new Uri("http://localhost/"), httClient: context.HttpClient)
                : context.ConnectAsync()).WaitAsync(Watchdog));
        Assert.AreSame(cause, error);
        Assert.AreEqual(0, context.Clock.ActiveTimers);
        context.BeforeRequest = (_, _) => Task.CompletedTask;
        using HttpResponseMessage response = await context.HttpClient.GetAsync("http://localhost/props");
        Assert.IsTrue(response.IsSuccessStatusCode);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CompletedOperationKeepsResultAfterDisposal(bool load)
    {
        using Context context = new();
        context.Initial = Models(load ? "unloaded" : "loaded");
        await using LLamaServer server = await context.ConnectAsync();
        Task operation = load ? server.Models[0].LoadAsync() : server.Models[0].UnloadAsync();
        context.Streams[0].Lifecycle("alpha", load ? "loaded" : "unloaded");
        await operation.WaitAsync(Watchdog);
        await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
        Assert.IsTrue(operation.IsCompletedSuccessfully);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CallerCancellationTakesPrecedenceForCallsAfterDisposal(bool load)
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
        using CancellationTokenSource caller = new();
        caller.Cancel();
        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            load ? server.Models[0].LoadAsync(caller.Token) : server.Models[0].UnloadAsync(caller.Token));
        Assert.AreEqual(caller.Token, error.CancellationToken);
        Assert.AreEqual(0, context.OperationRequests);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task RecordedFailureAndCallerCancellationKeepPrecedenceDuringShutdown(bool terminal, bool callerCanceled)
    {
        using Context context = new();
        TaskCompletionSource release = NewSignal();
        context.Operation = async _ =>
        {
            await release.Task;
            throw new ObjectDisposedException("interrupted request");
        };
        await using LLamaServer server = await context.ConnectAsync();
        using CancellationTokenSource caller = new();
        Model model = server.Models[0];
        Task operation = model.LoadAsync(caller.Token);
        IOException cause = new("recorded failure");
        try
        {
            if (terminal)
            {
                model.FailOperations(cause);
            }
            else
            {
                model.FailPendingOperation(cause);
            }

            if (callerCanceled)
            {
                caller.Cancel();
            }

            await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
            release.SetResult();
            if (callerCanceled)
            {
                OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => operation.WaitAsync(Watchdog));
                Assert.AreEqual(caller.Token, error.CancellationToken);
            }
            else
            {
                IOException error = await Assert.ThrowsExactlyAsync<IOException>(() => operation.WaitAsync(Watchdog));
                Assert.AreSame(cause, error);
            }

            await AssertDisposedOperationsAsync(model);
            Assert.AreEqual(1, context.OperationRequests);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestMethod]
    [DataRow("chat")]
    [DataRow("embedding")]
    [DataRow("reranking")]
    public async Task EveryModelTypeUsesTheServerLifetime(string kind)
    {
        using Context context = new();
        context.Initial.Data[0].Status.Args = kind switch
        {
            "embedding" => ["--embeddings"],
            "reranking" => ["--reranking"],
            _ => []
        };
        await using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        Assert.IsInstanceOfType(model, kind switch
        {
            "embedding" => typeof(EmbeddingModel),
            "reranking" => typeof(RerankerModel),
            _ => typeof(ChatCompletionModel)
        });
        Task operation = model.LoadAsync();
        await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
        await Assert.ThrowsAsync<OperationCanceledException>(() => operation.WaitAsync(Watchdog));
        await AssertDisposedOperationsAsync(model);
        Assert.AreEqual(1, context.OperationRequests);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisposalBeforeSupervisorStartsDisposesOwnedHttpClient(bool asynchronous)
    {
        // The public connection API creates its owned client internally. Construct that same
        // state without making a network request, including the pre-supervisor cleanup path.
        LLamaServer server = (LLamaServer)typeof(LLamaServer).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(Uri), typeof(string), typeof(HttpClient)], null)!.Invoke([new Uri("http://localhost/"), null, null]);
        RestClient client = (RestClient)typeof(LLamaServer).GetField("client", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;
        HttpClient httpClient = (HttpClient)typeof(RestClient).GetField("httpClient", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        Task shutdown = await StartDisposalAsync(server, asynchronous);
        await shutdown.WaitAsync(Watchdog);
        await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => httpClient.GetAsync("http://localhost/props"));
        Assert.IsTrue(server.EventProcessingTask.IsCompletedSuccessfully);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CleanupFailureIsSharedAndSynchronousDisposalReportsIt(bool asynchronous)
    {
        using Context context = new();
        InvalidOperationException cause = new("cancellation callback failed");
        context.Operation = async token =>
        {
            using CancellationTokenRegistration registration = token.Register(() => throw cause);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return JsonResponse("{}");
        };
        using ShutdownTraceListener listener = new();
        Trace.Listeners.Add(listener);
        LLamaServer server = await context.ConnectAsync();
        try
        {
            Task operation = server.Models[0].LoadAsync();
            Task first = await StartDisposalAsync(server, asynchronous);
            Task shared = server.DisposeAsync().AsTask();
            AggregateException failure = await Assert.ThrowsExactlyAsync<AggregateException>(() => shared.WaitAsync(Watchdog));
            Assert.IsTrue(failure.Flatten().InnerExceptions.Any(error => ReferenceEquals(error, cause)));
            if (asynchronous)
            {
                Assert.AreSame(first, shared);
            }
            else
            {
                Assert.IsTrue(first.IsCompletedSuccessfully);
                await listener.Reported.Task.WaitAsync(Watchdog);
            }

            Assert.AreSame(shared, server.DisposeAsync().AsTask());
            await Assert.ThrowsAsync<OperationCanceledException>(() => operation.WaitAsync(Watchdog));
            Assert.IsTrue(server.EventProcessingTask.IsCompletedSuccessfully);
            Assert.IsTrue(context.Streams[0].Disposed);
            Assert.AreEqual(0, context.Clock.ActiveTimers);
            Assert.IsNull(server.EventFailure);
            using HttpResponseMessage response = await context.HttpClient.GetAsync("http://localhost/props");
            Assert.IsTrue(response.IsSuccessStatusCode);
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }
    }

    [TestMethod]
    public async Task ConcurrentMixedDisposalCallsInitiateOneShutdown()
    {
        using Context context = new();
        TaskCompletionSource release = NewSignal();
        ControlledEventStream stream = context.NewStream();
        stream.CancellationCleanup = release.Task;
        DisposalTrackingStreamContent content = new(stream);
        context.Open = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        await using LLamaServer server = await context.ConnectAsync();
        await stream.ReadStarted.Task.WaitAsync(Watchdog);
        try
        {
            TaskCompletionSource start = NewSignal();
            Task<Task>[] calls = Enumerable.Range(0, 16).Select(index => Task.Run(async () =>
            {
                await start.Task;
                return await StartDisposalAsync(server, index % 2 == 0);
            })).ToArray();
            start.SetResult();
            Task[] shutdowns = await Task.WhenAll(calls).WaitAsync(Watchdog);
            await stream.CancellationObserved.Task.WaitAsync(Watchdog);
            Task shared = server.DisposeAsync().AsTask();
            Assert.IsFalse(shared.IsCompleted);
            for (int index = 0; index < shutdowns.Length; index++)
            {
                if (index % 2 == 0)
                {
                    Assert.AreSame(shared, shutdowns[index]);
                }
                else
                {
                    Assert.IsTrue(shutdowns[index].IsCompletedSuccessfully);
                }
            }

            release.SetResult();
            await Task.WhenAll(shutdowns.Append(shared)).WaitAsync(Watchdog);
            Assert.AreEqual(1, content.DisposeCount);
            Assert.AreEqual(0, context.Clock.ActiveTimers);
            Assert.IsNull(server.EventFailure);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StreamCleanupFailureStillAwaitsReaderAndPropagatesThroughAsyncDisposal(bool asynchronous)
    {
        using Context context = new();
        TaskCompletionSource release = NewSignal();
        ControlledEventStream stream = context.NewStream();
        stream.CancellationCleanup = release.Task;
        InvalidOperationException cause = new("stream cleanup failed");
        DisposalTrackingStreamContent content = new(stream) { Failure = cause };
        context.Open = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        LLamaServer server = await context.ConnectAsync();
        await stream.ReadStarted.Task.WaitAsync(Watchdog);
        try
        {
            Task first = await StartDisposalAsync(server, asynchronous);
            await stream.CancellationObserved.Task.WaitAsync(Watchdog);
            await UntilAsync(() => content.DisposeCount == 1);
            Assert.AreEqual(!asynchronous, first.IsCompleted);
            Task shared = server.DisposeAsync().AsTask();
            Assert.IsFalse(shared.IsCompleted);
            Assert.IsFalse(server.EventProcessingTask.IsCompleted);
            release.SetResult();
            InvalidOperationException failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => shared.WaitAsync(Watchdog));
            Assert.AreSame(cause, failure);
            Assert.IsTrue(server.EventProcessingTask.IsFaulted);
            Assert.AreSame(shared, server.DisposeAsync().AsTask());
            Assert.AreEqual(1, content.DisposeCount);
            Assert.AreEqual(0, context.Clock.ActiveTimers);
            Assert.IsNull(server.EventFailure);
            await AssertDisposedOperationsAsync(server.Models[0]);
            using HttpResponseMessage response = await context.HttpClient.GetAsync("http://localhost/props");
            Assert.IsTrue(response.IsSuccessStatusCode);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task QueuedOperationCannotDispatchBeforeLinkedCancellationCallbacksRun(bool load)
    {
        using Context context = new();
        context.Initial = Models(load ? "unloaded" : "loaded");
        await using LLamaServer server = await context.ConnectAsync();
        Task active = load ? server.Models[0].LoadAsync() : server.Models[0].UnloadAsync();
        Task queued = load ? server.Models[0].UnloadAsync() : server.Models[0].LoadAsync();
        TaskCompletionSource callbackStarted = NewSignal();
        TaskCompletionSource release = NewSignal();
        CancellationToken lifetime = (CancellationToken)typeof(LLamaServer).GetField(
            "lifetimeToken", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;
        using CancellationTokenRegistration registration = lifetime.Register(() =>
        {
            // This last registration runs first, holding back all linked-token callbacks.
            callbackStarted.TrySetResult();
            Assert.IsTrue(release.Task.Wait(Watchdog));
        });
        try
        {
            Task shutdown = await StartDisposalAsync(server, true);
            await callbackStarted.Task.WaitAsync(Watchdog);
            Assert.IsTrue(lifetime.IsCancellationRequested);
            await Assert.ThrowsAsync<OperationCanceledException>(() => active.WaitAsync(Watchdog));
            await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(Watchdog));
            Assert.AreEqual(1, context.OperationRequests);
            Assert.IsFalse(shutdown.IsCompleted);
            release.SetResult();
            await shutdown.WaitAsync(Watchdog);
            Assert.IsNull(server.EventFailure);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ShutdownCancelsPendingHttpEvenWhenSseCompletionAlreadyArrived(bool load)
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        context.Operation = _ => response.Task;
        await using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        Task operation = load ? model.LoadAsync() : model.UnloadAsync();
        model.SetModelStatus(load ? ModelStatus.Loaded : ModelStatus.Unloaded);
        TaskCompletionSource callbackStarted = NewSignal();
        TaskCompletionSource release = NewSignal();
        CancellationToken lifetime = (CancellationToken)typeof(LLamaServer).GetField(
            "lifetimeToken", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;
        using CancellationTokenRegistration registration = lifetime.Register(() =>
        {
            callbackStarted.TrySetResult();
            Assert.IsTrue(release.Task.Wait(Watchdog));
        });
        try
        {
            Task shutdown = await StartDisposalAsync(server, true);
            await callbackStarted.Task.WaitAsync(Watchdog);
            response.SetResult(JsonResponse("{\"success\":true}"));
            await Assert.ThrowsAsync<OperationCanceledException>(() => operation.WaitAsync(Watchdog));
            Assert.IsFalse(shutdown.IsCompleted);
            release.SetResult();
            await shutdown.WaitAsync(Watchdog);
            Assert.AreEqual(1, context.OperationRequests);
            Assert.IsNull(server.EventFailure);
        }
        finally
        {
            response.TrySetResult(JsonResponse("{\"success\":true}"));
            release.TrySetResult();
        }
    }

    private static async Task<Task> StartDisposalAsync(LLamaServer server, bool asynchronous)
    {
        // Put invocation under a watchdog so blocking synchronous disposal fails the test.
        return await Task.Factory.StartNew(() =>
        {
            if (asynchronous)
            {
                return server.DisposeAsync().AsTask();
            }

            server.Dispose();
            return Task.CompletedTask;
        }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default).WaitAsync(Watchdog);
    }

    private static async Task AssertDisposedOperationsAsync(Model model)
    {
        ObjectDisposedException load = await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => model.LoadAsync());
        ObjectDisposedException unload = await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => model.UnloadAsync());
        Assert.AreEqual(nameof(LLamaServer), load.ObjectName);
        Assert.AreEqual(nameof(LLamaServer), unload.ObjectName);
    }

    private sealed class DisposalTrackingStreamContent(Stream stream) : StreamContent(stream)
    {
        public int DisposeCount { get; private set; }
        public Exception? Failure { get; init; }

        protected override void Dispose(bool disposing)
        {
            this.DisposeCount++;
            base.Dispose(disposing);
            if (this.Failure is { } failure)
            {
                throw failure;
            }
        }
    }

    private sealed class ShutdownTraceListener : TraceListener
    {
        public TaskCompletionSource Reported { get; } = NewSignal();

        public override void Write(string? message)
        {
            if (message?.Contains("Server shutdown failed:", StringComparison.Ordinal) == true)
            {
                this.Reported.TrySetResult();
            }
        }

        public override void WriteLine(string? message) => this.Write(message);
    }
}