using System.Collections.Concurrent;
using System.Text.Json;
using LLamaServerClient;
using LLamaServerClient.DTO;
using LLamaServerClient.Server;

namespace UnitTests;

public sealed partial class SseRecoveryTests
{
    public static IEnumerable<object[]> LoadingProgressEventData =>
        from eventName in new[] { "model_status", "status_change" }
        from status in new[] { "loading", "LOADING", "LoAdInG" }
        select new object[] { eventName, status };

    [TestMethod]
    [DynamicData(nameof(LoadingProgressEventData))]
    public async Task LiveLoadingProgressPreservesUpdatesAndDoesNotCompleteLoad(string eventName, string status)
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> properties = NewCompletion<HttpResponseMessage>();
        context.Properties = (_, token) => properties.Task.WaitAsync(token);
        await using LLamaServer server = await context.ConnectAsync();
        Model model = server.Models[0];
        ConcurrentQueue<(object? Sender, ModelLoadingProgressEventArgs Args, ModelStatus Status)> updates = new();
        server.ModelLoadingProgress += (sender, args) => updates.Enqueue((sender, args, model.Status));
        Task load = model.LoadAsync();
        await UntilAsync(() => context.OperationRequests == 1);

        PublishLoadingProgress(context.Streams[0], "alpha", """{"stage":"text_model"}""", eventName, status);
        const string fractional = """{"stages":["text_model","mmproj"],"current":"text_model","value":0.375123456789}""";
        PublishLoadingProgress(context.Streams[0], "alpha", fractional, eventName, status);
        PublishLoadingProgress(context.Streams[0], "alpha", fractional, eventName, status);
        PublishLoadingProgress(context.Streams[0], "alpha", """{"current":"text_model","value":1.0}""", eventName, status);
        await UntilAsync(() => updates.Count == 4);

        (object? Sender, ModelLoadingProgressEventArgs Args, ModelStatus Status)[] observed = updates.ToArray();
        foreach ((object? Sender, ModelLoadingProgressEventArgs Args, ModelStatus Status) update in observed)
        {
            Assert.AreSame(server, update.Sender);
            Assert.AreEqual("alpha", update.Args.ModelId);
            Assert.AreEqual(ModelStatus.Loading, update.Status);
        }

        Assert.AreEqual("text_model", observed[0].Args.Stage);
        Assert.IsNull(observed[0].Args.Current);
        Assert.IsNull(observed[0].Args.Stages);
        Assert.IsNull(observed[0].Args.Value);
        foreach ((object? Sender, ModelLoadingProgressEventArgs Args, ModelStatus Status) update in observed.Skip(1).Take(2))
        {
            Assert.IsNull(update.Args.Stage);
            Assert.AreEqual("text_model", update.Args.Current);
            Assert.AreEqual(0.375123456789, update.Args.Value);
            CollectionAssert.AreEqual(new[] { "text_model", "mmproj" }, update.Args.Stages!.ToArray());
            Assert.IsTrue(((IList<string>)update.Args.Stages!).IsReadOnly);
        }

        Assert.AreNotSame(observed[1].Args, observed[2].Args);
        Assert.AreEqual(1.0, observed[3].Args.Value);
        Assert.AreEqual(0, context.PropertyRequests);
        Assert.IsFalse(load.IsCompleted);

        context.Streams[0].Lifecycle("alpha", "loaded");
        await UntilAsync(() => context.PropertyRequests == 1);
        Assert.IsFalse(load.IsCompleted);
        properties.SetResult(JsonResponse("{\"total_slots\":9}"));
        await load.WaitAsync(Watchdog);
        Assert.AreEqual(ModelStatus.Loaded, model.Status);
        Assert.AreEqual(4, updates.Count);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow("model_status")]
    [DataRow("status_change")]
    public async Task PartialProgressPreservesOmittedNullAndEmptyFields(string eventName)
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        ConcurrentQueue<ModelLoadingProgressEventArgs> updates = new();
        server.ModelLoadingProgress += (_, args) => updates.Enqueue(args);
        (string Json, string? Stage, string? Current, string[]? Stages, double? Value)[] cases =
        [
            ("{}", null, null, null, null),
            ("""{"stage":"text_model"}""", "text_model", null, null, null),
            ("""{"current":"text_model"}""", null, "text_model", null, null),
            ("""{"stages":["text_model","mmproj"]}""", null, null, ["text_model", "mmproj"], null),
            ("""{"value":0.625123456789}""", null, null, null, 0.625123456789),
            ("""{"stage":null,"current":null,"stages":null,"value":null}""", null, null, null, null),
            ("""{"stages":[]}""", null, null, [], null),
            ("""{"stage":"","current":"","value":0.0}""", "", "", null, 0.0),
            ("""{"value":-0.25}""", null, null, null, -0.25),
            ("""{"value":1.25}""", null, null, null, 1.25)
        ];
        foreach ((string Json, string? Stage, string? Current, string[]? Stages, double? Value) expected in cases)
        {
            PublishLoadingProgress(context.Streams[0], "alpha", expected.Json, eventName);
        }

        await UntilAsync(() => updates.Count == cases.Length);
        ModelLoadingProgressEventArgs[] observed = updates.ToArray();
        for (int i = 0; i < cases.Length; i++)
        {
            Assert.AreEqual(cases[i].Stage, observed[i].Stage);
            Assert.AreEqual(cases[i].Current, observed[i].Current);
            Assert.AreEqual(cases[i].Value, observed[i].Value);
            if (cases[i].Stages is { } stages)
            {
                CollectionAssert.AreEqual(stages, observed[i].Stages!.ToArray());
            }
            else
            {
                Assert.IsNull(observed[i].Stages);
            }
        }

        Assert.AreEqual(ModelStatus.Loading, server.Models[0].Status);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow("model_status", false)]
    [DataRow("model_status", true)]
    [DataRow("status_change", false)]
    [DataRow("status_change", true)]
    public async Task MissingOrNullProgressUpdatesStatusWithoutNotification(string eventName, bool nullProgress)
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        ConcurrentQueue<ModelLoadingProgressEventArgs> updates = new();
        server.ModelLoadingProgress += (_, args) => updates.Enqueue(args);
        if (nullProgress)
        {
            PublishLoadingProgress(context.Streams[0], "alpha", "null", eventName);
        }
        else
        {
            context.Streams[0].Publish(JsonSerializer.Serialize(new
            {
                model = "alpha", @event = eventName, data = new { status = "loading" }
            }));
        }

        // A later lifecycle update confirms the preceding event has finished processing.
        context.Streams[0].Lifecycle("beta", "downloading");
        await UntilAsync(() => server.Models[1].Status == ModelStatus.Downloading);
        Assert.AreEqual(ModelStatus.Loading, server.Models[0].Status);
        Assert.AreEqual(0, updates.Count);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    public async Task NonLoadingAndUnsupportedEventsDoNotPublishLoadingProgress()
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        ConcurrentQueue<ModelLoadingProgressEventArgs> updates = new();
        server.ModelLoadingProgress += (_, args) => updates.Enqueue(args);
        foreach (string eventName in new[] { "model_status", "status_change" })
        {
            foreach (string status in new[] { "loaded", "sleeping", "downloading", "incomplete", "unfamiliar" })
            {
                PublishLoadingProgress(context.Streams[0], "alpha", """{"stage":"text_model"}""", eventName, status);
            }
        }

        PublishLoadingProgress(context.Streams[0], "alpha", """{"value":0.5}""", "download_progress");
        context.Streams[0].Lifecycle("beta", "downloading");
        await UntilAsync(() => server.Models[1].Status == ModelStatus.Downloading);
        Assert.AreEqual(ModelStatus.Unknown, server.Models[0].Status);
        Assert.AreEqual(0, updates.Count);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow("model_status")]
    [DataRow("status_change")]
    public async Task UnknownModelProgressIsImmediateAndNotRepeatedDuringDiscovery(string eventName)
    {
        const string id = "models/模型 #1%2F?.gguf";
        using Context context = new();
        TaskCompletionSource<ModelsResponseDto> snapshot = NewCompletion<ModelsResponseDto>();
        context.Snapshot = token => snapshot.Task.WaitAsync(token);
        await using LLamaServer server = await context.ConnectAsync();
        ConcurrentQueue<(ModelLoadingProgressEventArgs Args, bool Discovered)> updates = new();
        server.ModelLoadingProgress += (_, args) => updates.Enqueue((args, server.Models.Any(model => model.Id == id)));
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        context.Streams[0].Publish("""{"event":"models_reload"}""");
        await UntilAsync(() => context.ModelRequests == 3);
        PublishLoadingProgress(context.Streams[0], id, """{"stage":"text_model"}""", eventName);
        PublishLoadingProgress(context.Streams[0], id, """{"current":"text_model","value":0.5}""", eventName);
        await UntilAsync(() => updates.Count == 2);
        foreach ((ModelLoadingProgressEventArgs Args, bool Discovered) update in updates)
        {
            Assert.AreEqual(id, update.Args.ModelId);
            Assert.IsFalse(update.Discovered);
        }

        // The first snapshot predates both events, so discovery must apply the buffered loading status.
        context.Snapshot = _ => Task.FromResult(new ModelsResponseDto { Data = [Dto("alpha"), Dto("beta"), Dto(id, "loading")] });
        snapshot.SetResult(Registry("alpha", "beta", id));
        await UntilAsync(() => context.ModelRequests == 4 && context.Clock.ActiveTimers == 0);
        Assert.AreEqual(ModelStatus.Loading, server.Models.Single(model => model.Id == id).Status);
        Assert.AreEqual(1, changes.Count);
        Assert.AreEqual(2, updates.Count);
        Assert.AreEqual("text_model", updates.First().Args.Stage);
        Assert.AreEqual(0.5, updates.Last().Args.Value);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProgressUsesExactServerIdForKnownModels(bool routerMode)
    {
        const string id = "models/模型-1%2F #.gguf";
        using Context context = new() { RouterMode = routerMode, Initial = Registry(id) };
        await using LLamaServer server = await context.ConnectAsync();
        ConcurrentQueue<ModelLoadingProgressEventArgs> updates = new();
        server.ModelLoadingProgress += (_, args) => updates.Enqueue(args);

        // Loading by another client is observable without calling LoadAsync here.
        PublishLoadingProgress(context.Streams[0], id, """{"value":0.25}""");
        await UntilAsync(() => updates.Count == 1);
        Assert.AreEqual(id, updates.Single().ModelId);
        Assert.AreEqual(ModelStatus.Loading, server.Models.Single().Status);
        if (!routerMode)
        {
            Assert.AreNotEqual(id, server.Models.Single().Id);
        }

        Assert.AreEqual(0, context.OperationRequests);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    public void LoadingProgressEventArgsCopyStagesIntoReadOnlySnapshots()
    {
        List<string> stages = ["text_model", "mmproj"];
        ModelLoadingProgressEventArgs args = new("exact/model.gguf", "text_model", "mmproj", stages, 0.123456789);
        stages[0] = "changed";
        stages.Clear();
        CollectionAssert.AreEqual(new[] { "text_model", "mmproj" }, args.Stages!.ToArray());
        IList<string> snapshot = (IList<string>)args.Stages!;
        Assert.IsTrue(snapshot.IsReadOnly);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot[0] = "changed");
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot.Add("changed"));
        Assert.AreEqual("exact/model.gguf", args.ModelId);
        Assert.AreEqual("text_model", args.Stage);
        Assert.AreEqual("mmproj", args.Current);
        Assert.AreEqual(0.123456789, args.Value);
        Assert.IsNull(new ModelLoadingProgressEventArgs("alpha").Stages);
        Assert.AreEqual(0, new ModelLoadingProgressEventArgs("alpha", stages: []).Stages!.Count);
        Assert.ThrowsExactly<ArgumentNullException>(() => new ModelLoadingProgressEventArgs(null!));
    }

    [TestMethod]
    public async Task ProgressUnsubscriptionStopsUpdatesAndResubscriptionDoesNotReplay()
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        ConcurrentQueue<ModelLoadingProgressEventArgs> first = new(), second = new();
        EventHandler<ModelLoadingProgressEventArgs> handler = (_, args) => first.Enqueue(args);
        server.ModelLoadingProgress += handler;
        PublishLoadingProgress(context.Streams[0], "alpha", """{"value":0.25}""");
        await UntilAsync(() => first.Count == 1);
        server.ModelLoadingProgress -= handler;
        PublishLoadingProgress(context.Streams[0], "alpha", """{"value":0.5}""");
        context.Streams[0].Lifecycle("beta", "downloading");
        await UntilAsync(() => server.Models[1].Status == ModelStatus.Downloading);
        Assert.AreEqual(1, first.Count);

        server.ModelLoadingProgress += (_, args) => second.Enqueue(args);
        context.Streams[0].Lifecycle("beta", "incomplete");
        await UntilAsync(() => server.Models[1].Status == ModelStatus.Incomplete);
        Assert.AreEqual(0, second.Count);
        PublishLoadingProgress(context.Streams[0], "alpha", """{"value":0.75}""");
        await UntilAsync(() => second.Count == 1);
        Assert.AreEqual(0.75, second.Single().Value);
        Assert.AreEqual(1, first.Count);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    public async Task ProgressSubscriberFailuresDoNotStopOtherSubscribersOrLifecycleProcessing()
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        ConcurrentQueue<int> calls = new();
        ConcurrentQueue<ModelLoadingProgressEventArgs> updates = new();
        server.ModelLoadingProgress += (_, _) =>
        {
            calls.Enqueue(1);
            throw new InvalidOperationException("subscriber failed");
        };
        server.ModelLoadingProgress += (_, args) =>
        {
            updates.Enqueue(args);
            calls.Enqueue(2);
        };
        Task load = server.Models[0].LoadAsync();
        PublishLoadingProgress(context.Streams[0], "alpha", """{"value":0.25}""");
        PublishLoadingProgress(context.Streams[0], "alpha", """{"value":0.5}""");
        await UntilAsync(() => calls.Count == 4);
        CollectionAssert.AreEqual(new[] { 1, 2, 1, 2 }, calls.ToArray());
        Assert.AreEqual(2, updates.Count);
        context.Streams[0].Lifecycle("alpha", "loaded");
        await load.WaitAsync(Watchdog);
        Assert.IsNull(server.EventFailure);
        Assert.IsFalse(server.EventProcessingTask.IsCompleted);
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task LoadingProgressDoesNotWriteToStandardOutputWithoutSubscribers()
    {
        TextWriter originalOutput = Console.Out;
        using StringWriter output = new();
        try
        {
            Console.SetOut(output);
            using Context context = new();
            await using LLamaServer server = await context.ConnectAsync();
            foreach (string eventName in new[] { "model_status", "status_change" })
            {
                PublishLoadingProgress(context.Streams[0], "alpha", """{"stage":"text_model"}""", eventName);
                PublishLoadingProgress(context.Streams[0], "alpha", """{"current":"text_model","value":0.5}""", eventName);
            }

            context.Streams[0].Lifecycle("beta", "downloading");
            await UntilAsync(() => server.Models[1].Status == ModelStatus.Downloading);
            Assert.AreEqual(ModelStatus.Loading, server.Models[0].Status);
            Assert.AreEqual(string.Empty, output.ToString());
            Assert.IsNull(server.EventFailure);
        }
        finally
        {
            Console.SetOut(originalOutput);
        }
    }

    private static void PublishLoadingProgress(
        ControlledEventStream stream, string model, string progress,
        string eventName = "status_change", string status = "loading")
        => stream.Publish(JsonSerializer.Serialize(new
        {
            model, @event = eventName, data = new { status, progress = JsonSerializer.Deserialize<JsonElement>(progress) }
        }));
}