using System.Net;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.DTO;
using LLamaServerClient.Transport;

namespace UnitTests;

[TestClass]
public sealed class ModelLifecycleTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    public static IEnumerable<object[]> AlternateTerminalData =>
        from scenario in new[] { (Load: true, Status: ModelStatus.Sleeping), (Load: false, Status: ModelStatus.Incomplete), (Load: true, Status: ModelStatus.Incomplete) }
        from initiallyMatching in new[] { false, true }
        from responseKind in new[] { 0, 1, 2 }
        select new object[] { scenario.Load, scenario.Status, initiallyMatching, responseKind };

    [TestMethod]
    [DynamicData(nameof(AlternateTerminalData))]
    public async Task AlternateTerminalResultsStillRequireHttpValidation(
        bool load, ModelStatus terminal, bool initiallyMatching, int responseKind)
    {
        using OperationContext context = new(load);

        void Notify()
        {
            if (terminal == ModelStatus.Sleeping)
            {
                context.Model.InitializeModelProperties(new ModelPropsDto { IsSleeping = true });
            }
            else
            {
                context.Model.SetModelStatus(terminal);
            }
        }

        if (initiallyMatching)
        {
            Notify();
        }

        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        context.Respond = token => response.Task.WaitAsync(token);
        Task operation = await context.StartAsync();
        if (!initiallyMatching)
        {
            Notify();
        }

        Assert.IsFalse(operation.IsCompleted);
        response.SetResult(Response(responseKind));

        if (load && terminal == ModelStatus.Incomplete && responseKind == 0)
        {
            InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => operation.WaitAsync(Watchdog));
            StringAssert.Contains(error.Message, "expected Loaded, received Incomplete");
        }
        else
        {
            await AssertResponseAsync(context, operation, responseKind);
        }

        await AssertSubsequentOperationAsync(context);
    }

    [TestMethod]
    public async Task SleepingLoadRequiresPropertiesForCurrentResidency()
    {
        using OperationContext context = new(load: true);
        context.Model.InitializeModelProperties(new ModelPropsDto { IsSleeping = true, TotalSlots = 7 });
        context.Model.SetModelStatus(ModelStatus.Downloading);
        context.Model.SetModelStatus(ModelStatus.Sleeping);

        Task load = await context.StartAsync();
        Assert.IsTrue(context.Model.IsSleeping);
        Assert.IsFalse(context.Model.PropertiesInitialized);
        Assert.AreEqual(7, context.Model.TotalSlots);
        Assert.IsFalse(load.IsCompleted);
        context.Model.InitializeModelProperties(new ModelPropsDto { IsSleeping = true, TotalSlots = 9 });
        await load.WaitAsync(Watchdog);
        Assert.AreEqual(9, context.Model.TotalSlots);
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task FirstAlternateTerminalResultSurvivesReadinessInvalidation(bool load, bool targetFirst)
    {
        using OperationContext context = new(load);
        void Resident() => context.Model.InitializeModelProperties(new ModelPropsDto { IsSleeping = true });
        void Stopped() => context.Model.SetModelStatus(ModelStatus.Incomplete);
        context.Respond = _ =>
        {
            if (load == targetFirst)
            {
                Resident();
            }
            else
            {
                Stopped();
            }

            context.Model.SetModelStatus(ModelStatus.Loading);
            if (load == targetFirst)
            {
                Stopped();
            }
            else
            {
                Resident();
            }

            return Task.FromResult(Response());
        };

        Task operation = await context.StartAsync();
        if (targetFirst)
        {
            await operation.WaitAsync(Watchdog);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => operation.WaitAsync(Watchdog));
        }
    }

    [TestMethod]
    [DataRow(ModelStatus.Loading)]
    [DataRow(ModelStatus.Downloading)]
    [DataRow(ModelStatus.Unloaded)]
    [DataRow(ModelStatus.Incomplete)]
    [DataRow(ModelStatus.Unknown)]
    public void NonresidentStatusInvalidatesReadinessAndSleepingImmediately(ModelStatus status)
    {
        using OperationContext context = new(load: true);
        context.Model.InitializeModelProperties(new ModelPropsDto { IsSleeping = true, ModelFtype = "known" });
        Assert.IsTrue(context.Model.IsSleeping);
        Assert.IsTrue(context.Model.PropertiesInitialized);
        context.Model.SetModelStatus(status);
        Assert.IsFalse(context.Model.IsSleeping);
        Assert.IsFalse(context.Model.PropertiesInitialized);
        Assert.AreEqual("known", context.Model.FType);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CompletionBeforeHttpReturnsIsPreserved(bool load)
    {
        using OperationContext context = new(load);
        context.Respond = _ =>
        {
            context.Model.SetModelStatus(context.Target);
            return Task.FromResult(Response());
        };

        await (await context.StartAsync()).WaitAsync(Watchdog);

        Assert.AreEqual(1, context.RequestCount);
        Assert.AreEqual(context.Target, context.Model.Status);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SynchronousHttpSuccessReturnsIncompleteTaskUntilNotification(bool load)
    {
        using OperationContext context = new(load);

        Task operation = await context.StartAsync();

        Assert.AreEqual(1, context.RequestCount);
        Assert.IsFalse(operation.IsCompleted);
        context.Model.SetModelStatus(ModelStatus.Unknown);
        context.Model.SetModelStatus(ModelStatus.Loading);
        Assert.IsFalse(operation.IsCompleted);
        context.Model.SetModelStatus(context.Target);
        await operation.WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow(true, 0)]
    [DataRow(false, 0)]
    [DataRow(true, 1)]
    [DataRow(false, 1)]
    [DataRow(true, 2)]
    [DataRow(false, 2)]
    public async Task EarlyNotificationStillRequiresHttpResponseValidation(bool load, int responseKind)
    {
        using OperationContext context = new(load);
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource requestStarted = NewSignal();
        context.Respond = token =>
        {
            context.Model.SetModelStatus(context.Target);
            requestStarted.SetResult();
            return response.Task.WaitAsync(token);
        };

        Task operation = await context.StartAsync();
        await requestStarted.Task.WaitAsync(Watchdog);
        Assert.IsFalse(operation.IsCompleted);
        response.SetResult(Response(responseKind));

        await AssertResponseAsync(context, operation, responseKind);
        await AssertSubsequentOperationAsync(context);
    }

    [TestMethod]
    [DataRow("model is not running")]
    [DataRow("MoDeL Is NoT RuNnInG")]
    public async Task UnloadNotRunningErrorSucceedsWithoutNotification(string message)
    {
        using OperationContext context = new(load: false);
        context.Respond = _ => Task.FromResult(ErrorResponse(HttpStatusCode.BadRequest, message));

        await (await context.StartAsync()).WaitAsync(Watchdog);

        Assert.AreEqual(1, context.RequestCount);
        Assert.AreEqual(ModelStatus.Loaded, context.Model.Status);
        await AssertSubsequentOperationAsync(context);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.BadRequest, "model is not found", false)]
    [DataRow(HttpStatusCode.BadRequest, "model is not found", true)]
    [DataRow(HttpStatusCode.ServiceUnavailable, "model is not running", false)]
    [DataRow(HttpStatusCode.ServiceUnavailable, "model is not running", true)]
    [DataRow(HttpStatusCode.ServiceUnavailable, "rejected", false)]
    [DataRow(HttpStatusCode.ServiceUnavailable, "rejected", true)]
    public async Task UnloadOtherErrorsFailDespiteEarlyNotification(
        HttpStatusCode status, string message, bool notifyEarly)
    {
        using OperationContext context = new(load: false);
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        context.Respond = token => response.Task.WaitAsync(token);

        Task operation = await context.StartAsync();
        Assert.AreEqual(1, context.RequestCount);
        Assert.IsFalse(operation.IsCompleted);
        if (notifyEarly)
        {
            context.Model.SetModelStatus(context.Target);
            Assert.IsFalse(operation.IsCompleted);
        }

        response.SetResult(ErrorResponse(status, message));

        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => operation.WaitAsync(Watchdog));
        Assert.AreEqual(status, error.StatusCode);
        StringAssert.Contains(error.Message, message);
        await AssertSubsequentOperationAsync(context);
        Assert.AreEqual(2, context.RequestCount);
    }

    [TestMethod]
    [DataRow(true, 0)]
    [DataRow(false, 0)]
    [DataRow(true, 1)]
    [DataRow(false, 1)]
    [DataRow(true, 2)]
    [DataRow(false, 2)]
    public async Task InitiallyMatchingStatusStillSendsAndValidatesHttp(bool load, int responseKind)
    {
        using OperationContext context = new(load);
        context.Model.SetModelStatus(context.Target);
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        context.Respond = token => response.Task.WaitAsync(token);

        Task operation = await context.StartAsync();

        Assert.AreEqual(1, context.RequestCount);
        Assert.IsFalse(operation.IsCompleted);
        response.SetResult(Response(responseKind));
        await AssertResponseAsync(context, operation, responseKind);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task InitiallyMatchingStatusChangingDuringHttpRequiresTerminalNotification(bool load)
    {
        using OperationContext context = new(load);
        context.Model.SetModelStatus(context.Target);
        context.Respond = _ =>
        {
            context.Model.SetModelStatus(ModelStatus.Loading);
            return Task.FromResult(Response());
        };

        Task operation = await context.StartAsync();

        Assert.IsFalse(operation.IsCompleted);
        context.Model.SetModelStatus(context.Target);
        await operation.WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OppositeTerminalNotificationFailsAfterHttpValidation(bool load)
    {
        using OperationContext context = new(load);
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        context.Respond = token => response.Task.WaitAsync(token);

        Task operation = await context.StartAsync();
        context.Model.SetModelStatus(context.Opposite);
        Assert.IsFalse(operation.IsCompleted);
        response.SetResult(Response());

        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => operation.WaitAsync(Watchdog));
        StringAssert.Contains(error.Message, $"expected {context.Target}, received {context.Opposite}");
        await AssertSubsequentOperationAsync(context);
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(false, false)]
    public async Task FirstTerminalNotificationRemainsStable(bool load, bool targetFirst)
    {
        using OperationContext context = new(load);
        ModelStatus first = targetFirst ? context.Target : context.Opposite;
        ModelStatus last = targetFirst ? context.Opposite : context.Target;
        context.Respond = _ =>
        {
            context.Model.SetModelStatus(first);
            context.Model.SetModelStatus(first);
            context.Model.SetModelStatus(ModelStatus.Loading);
            context.Model.SetModelStatus(last);
            return Task.FromResult(Response());
        };

        Task operation = await context.StartAsync();
        if (targetFirst)
        {
            await operation.WaitAsync(Watchdog);
        }
        else
        {
            InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => operation.WaitAsync(Watchdog));
            StringAssert.Contains(error.Message, $"expected {context.Target}, received {first}");
        }

        Assert.AreEqual(last, context.Model.Status);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CancellationDuringHttpCleansUpForNextOperation(bool load)
    {
        using OperationContext context = new(load);
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.Token);
        TaskCompletionSource<HttpResponseMessage> response = NewCompletion<HttpResponseMessage>();
        context.Respond = token => response.Task.WaitAsync(token);

        Task operation = await context.StartAsync(cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => operation.WaitAsync(Watchdog));
        await AssertSubsequentOperationAsync(context);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CancellationDuringCompletionWaitingCleansUpForNextOperation(bool load)
    {
        using OperationContext context = new(load);
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.Token);

        Task operation = await context.StartAsync(cancellation.Token);
        Assert.IsFalse(operation.IsCompleted);
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => operation.WaitAsync(Watchdog));
        await AssertSubsequentOperationAsync(context);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task QueuedCancellationLeavesActiveOperationAndWaiterIntact(bool load)
    {
        using OperationContext context = new(load);
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.Token);
        Task active = await context.StartAsync();
        Task queued = await context.StartAsync(cancellation.Token, !load);

        Assert.AreEqual(1, context.RequestCount);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(Watchdog));
        Assert.IsFalse(active.IsCompleted);
        context.Model.SetModelStatus(context.Target);
        await active.WaitAsync(Watchdog);
        Assert.AreEqual(1, context.RequestCount);
        await AssertSubsequentOperationAsync(context);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task QueuedOppositeOperationStartsAfterActiveOperationCompletes(bool load)
    {
        using OperationContext context = new(load);
        Task active = await context.StartAsync();
        TaskCompletionSource nextRequest = NewSignal();
        context.Respond = _ =>
        {
            nextRequest.SetResult();
            return Task.FromResult(Response());
        };
        Task queued = await context.StartAsync(operationLoad: !load);
        Assert.AreEqual(1, context.RequestCount);
        Assert.IsFalse(queued.IsCompleted);

        context.Model.SetModelStatus(context.Target);
        await active.WaitAsync(Watchdog);
        await nextRequest.Task.WaitAsync(Watchdog);
        Assert.AreEqual(2, context.RequestCount);
        Assert.IsFalse(queued.IsCompleted);
        context.Model.SetModelStatus(context.Opposite);
        await queued.WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ConcurrentCancellationAndNotificationsRemainSafe(bool load)
    {
        using OperationContext context = new(load);
        for (int trial = 0; trial < 32; trial++)
        {
            context.Model.SetModelStatus(ModelStatus.Loading);
            using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.Token);
            Task operation = await context.StartAsync(cancellation.Token);
            TaskCompletionSource start = NewSignal();
            Task cancel = Task.Run(async () =>
            {
                await start.Task.WaitAsync(context.Token);
                cancellation.Cancel();
            });

            Task notify = Task.Run(async () =>
            {
                await start.Task.WaitAsync(context.Token);
                context.Model.SetModelStatus(context.Target);
                context.Model.SetModelStatus(context.Target);
            });

            start.SetResult();
            await Task.WhenAll(cancel, notify).WaitAsync(Watchdog);
            try
            {
                await operation.WaitAsync(Watchdog);
            }
            catch (OperationCanceledException)
            {
                Assert.IsTrue(cancellation.IsCancellationRequested);
            }

            context.Model.SetModelStatus(context.Opposite);
        }

        await AssertSubsequentOperationAsync(context);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ConcurrentFailureAndNotificationsCannotCancelDisposedRegistration(bool load)
    {
        using OperationContext context = new(load);
        IOException failure = new("refresh failed");
        for (int trial = 0; trial < 32; trial++)
        {
            context.Model.SetModelStatus(ModelStatus.Loading);
            Task operation = await context.StartAsync();
            TaskCompletionSource start = NewSignal();
            Task fail = Task.Run(async () =>
            {
                await start.Task;
                context.Model.FailPendingOperation(failure, context.Target);
            });
            Task notify = Task.Run(async () =>
            {
                await start.Task;
                context.Model.SetModelStatus(context.Target);
            });
            start.SetResult();
            await Task.WhenAll(fail, notify).WaitAsync(Watchdog);
            try
            {
                await operation.WaitAsync(Watchdog);
            }
            catch (IOException error)
            {
                Assert.AreSame(failure, error);
            }
        }

        await AssertSubsequentOperationAsync(context);
    }

    private static async Task AssertResponseAsync(OperationContext context, Task operation, int responseKind)
    {
        if (responseKind == 0)
        {
            await operation.WaitAsync(Watchdog);
            return;
        }

        if (responseKind == 1)
        {
            HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => operation.WaitAsync(Watchdog));
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, error.StatusCode);
            StringAssert.Contains(error.Message, "rejected");
        }
        else
        {
            InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => operation.WaitAsync(Watchdog));
            StringAssert.Contains(error.Message, "success: false");
            StringAssert.Contains(error.Message, "test-model");
        }
    }

    private static async Task AssertSubsequentOperationAsync(OperationContext context)
    {
        // Late notifications after cleanup must be harmless and must not settle the next waiter.
        context.Model.SetModelStatus(context.Target);
        context.Model.SetModelStatus(context.Opposite);
        context.Model.SetModelStatus(ModelStatus.Loading);
        context.Respond = _ => Task.FromResult(Response());
        Task next = await context.StartAsync();
        Assert.IsFalse(next.IsCompleted);
        context.Model.SetModelStatus(context.Target);
        await next.WaitAsync(Watchdog);
    }

    private static HttpResponseMessage Response(int responseKind = 0)
    {
        return new HttpResponseMessage(responseKind == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
        {
            Content = new StringContent(responseKind switch
            {
                0 => "{\"success\":true}",
                1 => "{\"error\":{\"code\":503,\"message\":\"rejected\"}}",
                _ => "{\"success\":false}"
            })
        };
    }

    private static HttpResponseMessage ErrorResponse(HttpStatusCode status, string message)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                error = new { code = (int)status, message }
            }))
        };
    }

    private static TaskCompletionSource<T> NewCompletion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class OperationContext : IDisposable
    {
        private readonly RestClient client;
        private readonly HttpClient httpClient;
        private readonly CancellationTokenSource watchdog = new(Watchdog);
        private int requestCount;

        public OperationContext(bool load)
        {
            this.Load = load;
            this.httpClient = new HttpClient(new TestHttpMessageHandler((request, token) =>
            {
                Assert.AreEqual(HttpMethod.Post, request.Method);
                Assert.IsTrue(request.RequestUri!.AbsolutePath is "/models/load" or "/models/unload");
                Interlocked.Increment(ref this.requestCount);
                return this.Respond(token);
            }));
            this.client = new RestClient(new Uri("http://localhost/"), null, this.httpClient);
            this.Model = new ChatCompletionModel("test-model", this.client);
            this.Model.SetModelStatus(this.Opposite);
        }

        public bool Load { get; }

        public Model Model { get; }

        public ModelStatus Target => this.Load ? ModelStatus.Loaded : ModelStatus.Unloaded;

        public ModelStatus Opposite => this.Load ? ModelStatus.Unloaded : ModelStatus.Loaded;

        public CancellationToken Token => this.watchdog.Token;

        public int RequestCount => Volatile.Read(ref this.requestCount);

        public Func<CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } = _ => Task.FromResult(Response());

        public void Dispose()
        {
            this.watchdog.Cancel();
            this.watchdog.Dispose();
            this.client.Dispose();
            this.httpClient.Dispose();
        }

        public async Task<Task> StartAsync(CancellationToken? token = null, bool? operationLoad = null)
        {
            // Keep the invocation itself under a watchdog so a synchronous blocking regression fails.
            return await Task.Factory.StartNew(
                () => (operationLoad ?? this.Load)
                    ? this.Model.LoadAsync(token ?? this.Token)
                    : this.Model.UnloadAsync(token ?? this.Token),
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default).WaitAsync(Watchdog);
        }
    }
}