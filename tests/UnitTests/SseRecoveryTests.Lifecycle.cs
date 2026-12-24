using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.DTO;
using LLamaServerClient.Server;

namespace UnitTests;

public sealed partial class SseRecoveryTests
{
    public static IEnumerable<object[]> ResidentRefreshData =>
        from status in new[] { "loaded", "sleeping" }
        from sleeping in new[] { false, true }
        from eventBeforeLoad in new[] { false, true }
        select new object[] { status, sleeping, eventBeforeLoad };

    public static IEnumerable<object[]> SnapshotLifecycleData =>
        from status in new[] { "sleeping", "downloading", "incomplete" }
        from reconnect in new[] { false, true }
        from newModel in new[] { false, true }
        select new object[] { status, reconnect, newModel };

    [TestMethod]
    [DynamicData(nameof(ResidentRefreshData))]
    public async Task ResidentEventsRequireCurrentPropertiesToCompleteLoad(
        string status, bool sleeping, bool eventBeforeLoad)
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> properties = NewCompletion<HttpResponseMessage>();
        context.Properties = (_, token) => properties.Task.WaitAsync(token);
        await using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        if (eventBeforeLoad)
        {
            PublishLifecycle(context.Streams[0], "alpha", status, "status_change");
            await UntilAsync(() => context.PropertyRequests == 1);
        }

        Task load = model.LoadAsync();
        if (!eventBeforeLoad)
        {
            PublishLifecycle(context.Streams[0], "alpha", status, "status_change");
            await UntilAsync(() => context.PropertyRequests == 1);
        }

        Assert.AreEqual(status == "sleeping" ? ModelStatus.Sleeping : ModelStatus.Loading, model.Status);
        Assert.AreEqual(status == "sleeping", model.IsSleeping);
        Assert.IsFalse(model.PropertiesInitialized);
        Assert.IsNull(model.SamplingSettings);
        Assert.IsFalse(load.IsCompleted);
        properties.SetResult(JsonResponse(JsonSerializer.Serialize(new { is_sleeping = sleeping, total_slots = 9 })));
        await load.WaitAsync(Watchdog);
        Assert.AreEqual(sleeping ? ModelStatus.Sleeping : ModelStatus.Loaded, model.Status);
        Assert.AreEqual(sleeping, model.IsSleeping);
        Assert.IsTrue(model.PropertiesInitialized);
        Assert.AreEqual(9, model.TotalSlots);
        Assert.AreEqual(1, context.OperationRequests);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    public async Task SleepRetainsReadyPropertiesAndWakeupRefreshesWithoutLoadedMetadata()
    {
        using Context context = new();
        context.Initial.Data[0].ContextLength = 4096;
        context.Properties = (_, _) => Task.FromResult(JsonResponse("{\"model_ftype\":\"known\",\"total_slots\":7}"));
        await using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        Task load = model.LoadAsync();
        context.Streams[0].Lifecycle("alpha", "loaded");
        await load.WaitAsync(Watchdog);
        SamplingSettings? settings = model.SamplingSettings;

        context.Streams[0].Lifecycle("alpha", "sleeping");
        await UntilAsync(() => model.IsSleeping);
        Assert.AreEqual(ModelStatus.Sleeping, model.Status);
        Assert.AreEqual("known", model.FType);
        Assert.AreEqual(4096, model.MaxContextLength);
        Assert.AreEqual(7, model.TotalSlots);
        Assert.AreSame(settings, model.SamplingSettings);
        await model.LoadAsync().WaitAsync(Watchdog);
        Assert.AreEqual(1, context.PropertyRequests);

        TaskCompletionSource<HttpResponseMessage> wakeProperties = NewCompletion<HttpResponseMessage>();
        context.Properties = (_, token) => wakeProperties.Task.WaitAsync(token);
        PublishLifecycle(context.Streams[0], "alpha", "loaded", "status_change");
        await UntilAsync(() => context.PropertyRequests == 2);
        Task wake = model.LoadAsync();
        Assert.IsFalse(model.IsSleeping);
        Assert.AreEqual(ModelStatus.Loading, model.Status);
        Assert.IsFalse(model.PropertiesInitialized);
        Assert.AreSame(settings, model.SamplingSettings);
        Assert.AreEqual("known", model.FType);
        Assert.AreEqual(4096, model.MaxContextLength);
        Assert.IsFalse(wake.IsCompleted);
        wakeProperties.SetResult(JsonResponse("{\"total_slots\":9,\"model_ftype\":\"awake\"}"));
        await wake.WaitAsync(Watchdog);
        Assert.AreEqual(ModelStatus.Loaded, model.Status);
        Assert.AreEqual(9, model.TotalSlots);
        Assert.AreEqual("awake", model.FType);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task SleepSupersedesUnfinishedLoadedRefresh(bool staleFails, bool staleCompletesFirst)
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> stale = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource<HttpResponseMessage> current = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource canceled = NewSignal();
        context.Properties = async (_, token) =>
        {
            using CancellationTokenRegistration registration = token.Register(() => canceled.TrySetResult());
            return await stale.Task; // Simulate a late response even after cancellation.
        };
        await using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        Task load = model.LoadAsync();
        context.Streams[0].Lifecycle("alpha", "loaded");
        await UntilAsync(() => context.PropertyRequests == 1);
        context.Properties = (_, token) => current.Task.WaitAsync(token);
        context.Streams[0].Lifecycle("alpha", "sleeping");
        await UntilAsync(() => context.PropertyRequests == 2);
        await canceled.Task.WaitAsync(Watchdog);
        Assert.IsTrue(model.IsSleeping);
        Assert.IsFalse(model.PropertiesInitialized);
        Assert.IsFalse(load.IsCompleted);

        if (staleCompletesFirst)
        {
            CompleteStale();
            await UntilAsync(() => context.Clock.ActiveTimers == 1);
            Assert.AreEqual(0, model.TotalSlots);
            Assert.IsFalse(load.IsCompleted);
        }

        current.SetResult(JsonResponse("{\"is_sleeping\":true,\"total_slots\":9}"));
        await load.WaitAsync(Watchdog);
        if (!staleCompletesFirst)
        {
            CompleteStale();
        }

        await UntilAsync(() => context.Clock.ActiveTimers == 0);
        Assert.AreEqual(ModelStatus.Sleeping, model.Status);
        Assert.AreEqual(9, model.TotalSlots);
        Assert.IsNull(server.EventFailure);

        void CompleteStale() => stale.SetResult(JsonResponse("{\"total_slots\":1}",
            staleFails ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public async Task CurrentSleepingRefreshFailureFailsPendingLoad(int failureKind)
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> properties = NewCompletion<HttpResponseMessage>();
        context.Properties = (_, token) => properties.Task.WaitAsync(token);
        await using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        Task load = model.LoadAsync();
        context.Streams[0].Lifecycle("alpha", "sleeping");
        await UntilAsync(() => context.PropertyRequests == 1);
        Assert.IsTrue(model.IsSleeping);
        if (failureKind == 2)
        {
            context.Clock.Advance(context.Timing.RefreshTimeout);
            await Assert.ThrowsExactlyAsync<TimeoutException>(() => load.WaitAsync(Watchdog));
        }
        else if (failureKind == 1)
        {
            properties.SetResult(JsonResponse("{\"chat_template_caps\":null}"));
            await Assert.ThrowsExactlyAsync<JsonException>(() => load.WaitAsync(Watchdog));
        }
        else
        {
            properties.SetResult(JsonResponse("{}", HttpStatusCode.ServiceUnavailable));
            await Assert.ThrowsExactlyAsync<HttpRequestException>(() => load.WaitAsync(Watchdog));
        }

        Assert.AreEqual(ModelStatus.Unknown, model.Status);
        Assert.IsFalse(model.IsSleeping);
        Assert.IsFalse(model.PropertiesInitialized);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow("loaded", false)]
    [DataRow("loaded", true)]
    [DataRow("sleeping", false)]
    [DataRow("sleeping", true)]
    public async Task InitialResidentPropertiesChooseStatusBeforeConnectionReturns(string listedStatus, bool sleeping)
    {
        using Context context = new() { Initial = Models(listedStatus), WaitForInitialReconciliation = false };
        TaskCompletionSource<HttpResponseMessage> properties = NewCompletion<HttpResponseMessage>();
        context.InitialProperties = token => properties.Task.WaitAsync(token);
        context.InitialSnapshot = token => NewCompletion<ModelsResponseDto>().Task.WaitAsync(token);
        Task<LLamaServer> connection = context.ConnectAsync();
        await UntilAsync(() => context.PropertyRequests == 1);
        Assert.IsFalse(connection.IsCompleted);
        Assert.AreEqual(0, context.OpenCount);
        properties.SetResult(JsonResponse(JsonSerializer.Serialize(new { is_sleeping = sleeping, total_slots = 7 })));
        await using LLamaServer server = await connection.WaitAsync(Watchdog);
        Model model = server.Models[0];
        Assert.AreEqual(sleeping ? ModelStatus.Sleeping : ModelStatus.Loaded, model.Status);
        Assert.AreEqual(sleeping, model.IsSleeping);
        Assert.IsTrue(model.PropertiesInitialized);
        Assert.AreEqual(7, model.TotalSlots);
        await model.LoadAsync().WaitAsync(Watchdog);
        Assert.AreEqual(1, context.PropertyRequests);
    }

    [TestMethod]
    [DataRow("loaded")]
    [DataRow("sleeping")]
    public async Task InitialSubscriptionPreservesReadySleepingPropertiesWithoutAnotherRefresh(string listedStatus)
    {
        using Context context = new() { Initial = Models(listedStatus) };
        context.InitialProperties = _ => Task.FromResult(JsonResponse("{\"is_sleeping\":true,\"total_slots\":7}"));
        await using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        Assert.IsTrue(model.IsSleeping);
        Assert.IsTrue(model.PropertiesInitialized);
        Assert.AreEqual(7, model.TotalSlots);
        Assert.AreEqual(1, context.PropertyRequests);
        await model.LoadAsync().WaitAsync(Watchdog);
        Assert.AreEqual(1, context.PropertyRequests);
    }

    [TestMethod]
    public async Task SleepingSnapshotSupersedesLoadedRefreshAndLaterSnapshotsReuseReadyProperties()
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> stale = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource<HttpResponseMessage> current = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource canceled = NewSignal();
        context.Properties = async (_, token) =>
        {
            using CancellationTokenRegistration registration = token.Register(() => canceled.TrySetResult());
            return await stale.Task;
        };
        await using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        Task load = model.LoadAsync();
        context.Streams[0].Lifecycle("alpha", "loaded");
        await UntilAsync(() => context.PropertyRequests == 1);
        context.Properties = (_, token) => current.Task.WaitAsync(token);
        context.Snapshot = _ => Task.FromResult(Models("sleeping"));
        await ReloadAsync(context, waitForIdle: false);
        await UntilAsync(() => context.PropertyRequests == 2);
        await canceled.Task.WaitAsync(Watchdog);
        Assert.IsTrue(model.IsSleeping);
        Assert.IsFalse(model.PropertiesInitialized);
        Assert.IsFalse(load.IsCompleted);
        stale.SetResult(JsonResponse("{\"total_slots\":1}"));
        await UntilAsync(() => context.Clock.ActiveTimers == 1);
        Assert.AreEqual(0, model.TotalSlots);
        Assert.IsFalse(load.IsCompleted);
        current.SetResult(JsonResponse("{\"is_sleeping\":true,\"total_slots\":9,\"model_ftype\":\"known\"}"));
        await load.WaitAsync(Watchdog);
        await UntilAsync(() => context.Clock.ActiveTimers == 0);
        SamplingSettings? settings = model.SamplingSettings;
        await ReloadAsync(context);
        Assert.AreEqual(2, context.PropertyRequests);
        Assert.AreEqual(9, model.TotalSlots);
        Assert.AreSame(settings, model.SamplingSettings);
        Assert.IsTrue(model.IsSleeping);
        Assert.IsTrue(model.PropertiesInitialized);
    }

    [TestMethod]
    [DataRow("downloading")]
    [DataRow("incomplete")]
    [DataRow("unloaded")]
    [DataRow("future_status")]
    public async Task NonresidentTransitionsSupersedeSleepingRefresh(string status)
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> stale = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource canceled = NewSignal();
        context.Properties = async (_, token) =>
        {
            using CancellationTokenRegistration registration = token.Register(() => canceled.TrySetResult());
            return await stale.Task;
        };
        await using LLamaServer server = await context.ConnectAsync();
        using CancellationTokenSource caller = new();
        Model model = server.Models[0];
        Task load = model.LoadAsync(caller.Token);
        context.Streams[0].Lifecycle("alpha", "sleeping");
        await UntilAsync(() => context.PropertyRequests == 1);
        context.Streams[0].Lifecycle("alpha", status);
        await UntilAsync(() => model.Status == Model.ConvertStatus(status));
        await canceled.Task.WaitAsync(Watchdog);
        stale.SetResult(JsonResponse("{\"is_sleeping\":true,\"total_slots\":1}"));
        await UntilAsync(() => context.Clock.ActiveTimers == 0);
        Assert.AreEqual(Model.ConvertStatus(status), model.Status);
        Assert.IsFalse(model.IsSleeping);
        Assert.IsFalse(model.PropertiesInitialized);
        Assert.AreEqual(0, model.TotalSlots);
        if (status is "incomplete" or "unloaded")
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => load.WaitAsync(Watchdog));
        }
        else
        {
            Assert.IsFalse(load.IsCompleted);
            caller.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => load.WaitAsync(Watchdog));
        }
    }

    [TestMethod]
    [DynamicData(nameof(SnapshotLifecycleData))]
    public async Task SnapshotsRecognizeLifecycleForRetainedAndDiscoveredModels(string status, bool reconnect, bool newModel)
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> properties = NewCompletion<HttpResponseMessage>();
        context.Properties = (_, token) => properties.Task.WaitAsync(token);
        await using LLamaServer server = await context.ConnectAsync();
        Model retained = server.Models[0];
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        string id = newModel ? "gamma" : "alpha";
        context.Snapshot = _ => Task.FromResult(new ModelsResponseDto
        {
            Data = newModel ? [Dto("alpha"), Dto("beta"), Dto(id, status)] : [Dto(id, status), Dto("beta")]
        });
        if (reconnect)
        {
            context.Streams[0].Complete();
            await AdvanceRetryAsync(context, 0);
        }
        else
        {
            await ReloadAsync(context, waitForIdle: false);
        }

        await UntilAsync(() => server.Models.Any(model => model.Id == id && model.Status == Model.ConvertStatus(status)));
        Model model = server.Models.Single(model => model.Id == id);
        Assert.AreSame(retained, server.Models[0]);
        Assert.AreEqual(status == "sleeping", model.IsSleeping);
        Assert.IsFalse(model.PropertiesInitialized);
        if (newModel)
        {
            await UntilAsync(() => changes.Count == 1);
        }

        if (status == "sleeping")
        {
            await UntilAsync(() => context.PropertyRequests == 1);
            Task load = model.LoadAsync();
            Assert.IsFalse(load.IsCompleted);
            properties.SetResult(JsonResponse("{\"is_sleeping\":true,\"total_slots\":9}"));
            await load.WaitAsync(Watchdog);
            Assert.AreEqual(9, model.TotalSlots);
        }
        else
        {
            Assert.AreEqual(0, context.PropertyRequests);
            Assert.IsNull(model.SamplingSettings);
        }

        Assert.AreEqual(newModel ? 1 : 0, changes.Count);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow("downloading")]
    [DataRow("incomplete")]
    public async Task NonresidentEventsInvalidateReadySleepingProperties(string status)
    {
        using Context context = new();
        context.Properties = (_, _) => Task.FromResult(JsonResponse("{\"is_sleeping\":true,\"model_ftype\":\"known\"}"));
        await using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        Task first = model.LoadAsync();
        context.Streams[0].Lifecycle("alpha", "sleeping");
        await first.WaitAsync(Watchdog);
        PublishLifecycle(context.Streams[0], "alpha", status, "status_change");
        await UntilAsync(() => model.Status == Model.ConvertStatus(status));
        Assert.IsFalse(model.IsSleeping);
        Assert.IsFalse(model.PropertiesInitialized);
        Assert.AreEqual("known", model.FType);
        context.Streams[0].Lifecycle("alpha", "sleeping");
        await UntilAsync(() => context.PropertyRequests == 2 && model.PropertiesInitialized);
        await model.LoadAsync().WaitAsync(Watchdog);
        Assert.IsTrue(model.IsSleeping);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task IncompleteCompletesUnloadAndFailsLoad(bool load, bool snapshot)
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        if (load)
        {
            model.SetModelStatus(ModelStatus.Loading);
        }
        else
        {
            model.SetModelStatus(ModelStatus.Loaded);
        }

        Task operation = load ? model.LoadAsync() : model.UnloadAsync();
        if (snapshot)
        {
            context.Snapshot = _ => Task.FromResult(Models("incomplete"));
            await ReloadAsync(context);
        }
        else
        {
            PublishLifecycle(context.Streams[0], "alpha", "incomplete", "status_change");
        }

        if (load)
        {
            InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => operation.WaitAsync(Watchdog));
            StringAssert.Contains(error.Message, "expected Loaded, received Incomplete");
        }
        else
        {
            await operation.WaitAsync(Watchdog);
        }

        Assert.AreEqual(ModelStatus.Incomplete, model.Status);
        Assert.AreEqual(0, context.PropertyRequests);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SleepingRefreshCannotPublishAfterDisconnectOrRemoval(bool remove)
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> stale = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource canceled = NewSignal();
        context.Properties = async (_, token) =>
        {
            using CancellationTokenRegistration registration = token.Register(() => canceled.TrySetResult());
            return await stale.Task;
        };
        await using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        Task load = model.LoadAsync();
        context.Streams[0].Lifecycle("alpha", "sleeping");
        await UntilAsync(() => context.PropertyRequests == 1);
        if (remove)
        {
            context.Streams[0].Publish("""{"event":"model_remove","model":"alpha"}""");
        }
        else
        {
            context.Streams[0].Complete();
        }

        await UntilAsync(() => model.Status == ModelStatus.Unknown);
        await canceled.Task.WaitAsync(Watchdog);
        stale.SetResult(JsonResponse("{\"is_sleeping\":true,\"total_slots\":1}"));
        await UntilAsync(() => remove ? context.Clock.ActiveTimers == 0 : context.Clock.NextDelay == context.Timing.RetryDelays[0]);
        Assert.AreEqual(ModelStatus.Unknown, model.Status);
        Assert.IsFalse(model.IsSleeping);
        Assert.IsFalse(model.PropertiesInitialized);
        Assert.AreEqual(0, model.TotalSlots);
        if (remove)
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => load.WaitAsync(Watchdog));
        }
        else
        {
            Assert.IsFalse(load.IsCompleted);
            context.Properties = (_, _) => Task.FromResult(JsonResponse("{\"is_sleeping\":true,\"total_slots\":9}"));
            context.Snapshot = _ => Task.FromResult(Models("sleeping"));
            await AdvanceRetryAsync(context, 0);
            await load.WaitAsync(Watchdog);
            Assert.AreEqual(ModelStatus.Sleeping, model.Status);
            Assert.AreEqual(9, model.TotalSlots);
        }
    }

    private static void PublishLifecycle(ControlledEventStream stream, string model, string status, string eventName) =>
        stream.Publish(JsonSerializer.Serialize(new { model, @event = eventName, data = new { status, exit_code = 0 } }));
}