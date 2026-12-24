using System.Collections.Concurrent;
using System.Net;
using LLamaServerClient;
using LLamaServerClient.DTO;
using LLamaServerClient.Embeddings;
using LLamaServerClient.Reranking;
using LLamaServerClient.Server;

namespace UnitTests;

public sealed partial class SseRecoveryTests
{
    [TestMethod]
    public async Task ReconciliationPrioritizesExplicitFlagsForNewModels()
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        ModelDto embeddingNamed = Dto("new-embedding");
        embeddingNamed.Status.Args = ["--reranking"];
        ModelDto rerankingNamed = Dto("new-reranking");
        rerankingNamed.Status.Args = ["--embedding"];
        context.Snapshot = _ => Task.FromResult(new ModelsResponseDto
        {
            Data = [Dto("alpha"), Dto("beta"), embeddingNamed, rerankingNamed]
        });

        await ReloadAsync(context);
        await UntilAsync(() => changes.Count == 1);

        Model reranker = server.Models.Single(model => model.Id == "new-embedding");
        Model embedding = server.Models.Single(model => model.Id == "new-reranking");
        Assert.IsInstanceOfType<RerankerModel>(reranker);
        Assert.IsInstanceOfType<EmbeddingModel>(embedding);
        CollectionAssert.AreEquivalent(new[] { reranker, embedding }, changes.Single().AddedModels.ToArray());
        Assert.AreEqual(0, changes.Single().RemovedModels.Count);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    public async Task ReloadCommitsAdditionsAndRemovalsTogetherAndPreservesRetainedInstances()
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        IReadOnlyList<Model> before = server.Models;
        Model alpha = before[0], beta = before[1];
        ConcurrentQueue<(ModelsChangedEventArgs Args, IReadOnlyList<Model> Visible, object? Sender)> changes = new();
        server.ModelsChanged += (sender, args) => changes.Enqueue((args, server.Models, sender));
        context.Snapshot = _ => Task.FromResult(Registry("beta", "new-embedding"));

        await ReloadAsync(context);

        Assert.AreEqual(1, changes.Count);
        (ModelsChangedEventArgs Args, IReadOnlyList<Model> Visible, object? Sender) change = changes.Single();
        Assert.AreSame(server, change.Sender);
        Assert.AreSame(server.Models, change.Visible);
        Assert.AreSame(beta, server.Models.Single(model => model.Id == "beta"));
        Assert.AreSame(alpha, change.Args.RemovedModels.Single());
        Assert.AreSame(server.Models.Single(model => model.Id == "new-embedding"), change.Args.AddedModels.Single());
        Assert.IsInstanceOfType<EmbeddingModel>(change.Args.AddedModels.Single());
        CollectionAssert.AreEquivalent(new[] { "beta", "new-embedding" }, change.Visible.Select(model => model.Id).ToArray());
        Assert.AreEqual(ModelStatus.Unknown, alpha.Status);
        CollectionAssert.AreEqual(new[] { "alpha", "beta" }, before.Select(model => model.Id).ToArray());
        Assert.ThrowsExactly<NotSupportedException>(() => ((IList<Model>)server.Models).Clear());
        Assert.ThrowsExactly<NotSupportedException>(() => ((IList<Model>)change.Args.AddedModels).Clear());
        Assert.ThrowsExactly<NotSupportedException>(() => ((IList<Model>)change.Args.RemovedModels).Clear());
    }

    [TestMethod]
    public async Task MetadataAndLifecycleChangesDoNotNotifyOrRepublishMembership()
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        IReadOnlyList<Model> before = server.Models;
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        context.Snapshot = _ => Task.FromResult(new ModelsResponseDto
        {
            Data = [new ModelDto { Id = "alpha", ContextLength = 4096, Status = new ModelStatusDto { Value = "loaded" } }, Dto("beta")]
        });

        await ReloadAsync(context);
        Assert.AreEqual(4096, server.Models[0].MaxContextLength);
        Assert.AreEqual(ModelStatus.Loaded, server.Models[0].Status);
        context.Streams[0].Lifecycle("alpha", "unloaded");
        await UntilAsync(() => server.Models[0].Status == ModelStatus.Unloaded);
        context.Snapshot = _ => Task.FromResult(Registry("alpha", "beta"));
        await ReloadAsync(context);

        Assert.AreSame(before, server.Models);
        Assert.AreEqual(0, changes.Count);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExplicitRemovalFailsActiveQueuedAndFutureOperationsAndIgnoresDuplicates(bool duringHttp)
    {
        using Context context = new();
        if (duringHttp)
        {
            context.Operation = token => NewCompletion<HttpResponseMessage>().Task.WaitAsync(token);
        }

        await using LLamaServer server = await context.ConnectAsync();
        Model removed = server.Models[0];
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        Task active = removed.LoadAsync(), queued = removed.UnloadAsync();
        await UntilAsync(() => context.OperationRequests == 1);
        context.Streams[0].Publish("""{"event":"model_remove","model":"alpha"}""");
        InvalidOperationException failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => active.WaitAsync(Watchdog));
        StringAssert.Contains(failure.Message, "no longer listed");
        Assert.AreSame(failure, await CaptureFailureAsync(queued));
        Assert.AreSame(failure, await CaptureFailureAsync(removed.LoadAsync()));
        Assert.AreSame(failure, await CaptureFailureAsync(removed.UnloadAsync()));
        await UntilAsync(() => changes.Count == 1);
        Assert.AreEqual(ModelStatus.Unknown, removed.Status);
        Assert.AreSame(removed, changes.Single().RemovedModels.Single());
        Assert.AreEqual(0, changes.Single().AddedModels.Count);
        Assert.AreEqual(1, server.Models.Count);
        Assert.AreEqual(1, context.OperationRequests);
        context.Streams[0].Publish("""{"event":"model_remove","model":"alpha"}""");
        context.Streams[0].Publish("""{"event":"model_remove","model":"never-listed"}""");
        context.Snapshot = _ => Task.FromResult(Registry("beta"));
        await ReloadAsync(context);
        Assert.AreEqual(1, changes.Count);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow("unknown-model")]
    [DataRow("download_finished")]
    [DataRow("download_failed")]
    [DataRow("malformed")]
    public async Task DiscoveryHintsAddLoadedModelsBeforePropertyRefreshCompletes(string hint)
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> properties = NewCompletion<HttpResponseMessage>();
        context.Properties = (_, token) => properties.Task.WaitAsync(token);
        await using LLamaServer server = await context.ConnectAsync();
        ConcurrentQueue<(ModelsChangedEventArgs Args, ModelStatus Status)> changes = new();
        server.ModelsChanged += (_, args) => changes.Enqueue((args, args.AddedModels.Single().Status));
        context.Snapshot = _ => Task.FromResult(new ModelsResponseDto { Data = [Dto("alpha"), Dto("beta"), Dto("gamma", "loaded")] });

        switch (hint)
        {
            case "unknown-model": context.Streams[0].Lifecycle("gamma", "unloaded"); break;
            case "malformed": context.Streams[0].Publish("{"); break;
            default: context.Streams[0].Publish($$"""{"event":"{{hint}}"}"""); break;
        }

        await UntilAsync(() => changes.Count == 1);
        Model gamma = server.Models.Single(model => model.Id == "gamma");
        Assert.AreSame(gamma, changes.Single().Args.AddedModels.Single());
        Assert.AreEqual(ModelStatus.Loading, changes.Single().Status);
        Assert.AreEqual(ModelStatus.Loading, gamma.Status);
        Assert.IsNull(gamma.SamplingSettings);
        properties.SetResult(JsonResponse("{\"total_slots\":7}"));
        await UntilAsync(() => gamma.Status == ModelStatus.Loaded && context.Clock.ActiveTimers == 0);
        Assert.AreEqual(7, gamma.TotalSlots);
        Assert.AreEqual(1, changes.Count);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    public async Task ReconnectDiscoversRegistryChangesWithoutReplacingRetainedModels()
    {
        using Context context = new();
        context.Snapshot = _ => Task.FromResult(Registry("beta", "gamma"));
        await using LLamaServer server = await context.ConnectAsync();
        Model beta = server.Models[1];
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        context.Streams[0].Complete();
        await AdvanceRetryAsync(context, 0);
        await UntilAsync(() => changes.Count == 1 && context.Clock.ActiveTimers == 0);
        Assert.AreSame(beta, server.Models.Single(model => model.Id == "beta"));
        Assert.AreEqual("gamma", changes.Single().AddedModels.Single().Id);
        Assert.AreEqual("alpha", changes.Single().RemovedModels.Single().Id);
        Assert.AreEqual(3, context.ModelRequests);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    public async Task InitialSubscriptionGapIsReconciledAfterReaderStarts()
    {
        using Context context = new() { WaitForInitialReconciliation = false };
        TaskCompletionSource<ModelsResponseDto> snapshot = NewCompletion<ModelsResponseDto>();
        context.InitialSnapshot = async token =>
        {
            await context.Streams[0].ReadStarted.Task.WaitAsync(token);
            return await snapshot.Task.WaitAsync(token);
        };
        await using LLamaServer server = await context.ConnectAsync();
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        Assert.AreEqual(2, server.Models.Count);
        Assert.AreEqual(0, changes.Count);
        await UntilAsync(() => context.ModelRequests == 2);
        snapshot.SetResult(Registry("beta", "gamma"));
        await UntilAsync(() => changes.Count == 1 && context.Clock.ActiveTimers == 0);
        Assert.AreEqual("gamma", changes.Single().AddedModels.Single().Id);
        Assert.AreEqual("alpha", changes.Single().RemovedModels.Single().Id);
        Assert.AreEqual(1, context.OpenCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RegistryEventsDiscardInFlightSnapshotsAndCoalesceOneFollowup(bool removal)
    {
        using Context context = new();
        TaskCompletionSource<ModelsResponseDto> stale = NewCompletion<ModelsResponseDto>();
        TaskCompletionSource<ModelsResponseDto> fresh = NewCompletion<ModelsResponseDto>();
        int requests = 0;
        context.Snapshot = token => (Interlocked.Increment(ref requests) == 1 ? stale.Task : fresh.Task).WaitAsync(token);
        await using LLamaServer server = await context.ConnectAsync();
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        context.Streams[0].Publish("""{"event":"models_reload"}""");
        await UntilAsync(() => context.ModelRequests == 3);
        if (removal)
        {
            context.Streams[0].Publish("""{"event":"model_remove","model":"alpha"}""");
            await UntilAsync(() => changes.Count == 1);
        }
        else
        {
            context.Streams[0].Publish("""{"event":"models_reload"}""");
            context.Streams[0].Publish("""{"event":"models_reload"}""");
        }

        // A lifecycle transition provides a barrier after the queued registry events.
        context.Streams[0].Lifecycle("beta", "loading");
        await UntilAsync(() => server.Models.Single(model => model.Id == "beta").Status == ModelStatus.Loading);
        Assert.AreEqual(3, context.ModelRequests);
        stale.SetResult(Registry("alpha", "stale"));
        await UntilAsync(() => context.ModelRequests == 4);
        Assert.IsFalse(server.Models.Any(model => model.Id == "stale"));
        Assert.AreEqual(removal ? 1 : 0, changes.Count);
        fresh.SetResult(Registry("beta", "fresh"));
        await UntilAsync(() => context.Clock.ActiveTimers == 0);
        Assert.AreEqual(removal ? 2 : 1, changes.Count);
        Assert.AreEqual(4, context.ModelRequests);
        CollectionAssert.AreEquivalent(new[] { "beta", "fresh" }, server.Models.Select(model => model.Id).ToArray());
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OmissionAfterNewerLifecycleRequiresFreshConfirmation(bool stillMissing)
    {
        using Context context = new();
        TaskCompletionSource<ModelsResponseDto> stale = NewCompletion<ModelsResponseDto>();
        TaskCompletionSource<ModelsResponseDto> fresh = NewCompletion<ModelsResponseDto>();
        int requests = 0;
        context.Snapshot = token => (Interlocked.Increment(ref requests) == 1 ? stale.Task : fresh.Task).WaitAsync(token);
        await using LLamaServer server = await context.ConnectAsync();
        Model alpha = server.Models[0];
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        context.Streams[0].Publish("""{"event":"models_reload"}""");
        await UntilAsync(() => context.ModelRequests == 3);
        context.Streams[0].Lifecycle("alpha", "loading");
        await UntilAsync(() => alpha.Status == ModelStatus.Loading);
        stale.SetResult(Registry("beta"));
        await UntilAsync(() => context.ModelRequests == 4);
        Assert.AreSame(alpha, server.Models[0]);
        Assert.AreEqual(0, changes.Count);
        fresh.SetResult(stillMissing ? Registry("beta") : Registry("alpha", "beta"));
        await UntilAsync(() => context.Clock.ActiveTimers == 0);
        Assert.AreEqual(stillMissing ? 1 : 2, server.Models.Count);
        Assert.AreEqual(stillMissing ? 1 : 0, changes.Count);
        Assert.AreEqual(stillMissing ? ModelStatus.Unknown : ModelStatus.Unloaded, alpha.Status);
    }

    [TestMethod]
    [DataRow("loaded")]
    [DataRow("unloaded")]
    [DataRow("sleeping")]
    [DataRow("downloading")]
    [DataRow("incomplete")]
    public async Task LatestUnknownLifecycleAfterSnapshotStartsOverridesDiscoveredStatus(string latestStatus)
    {
        using Context context = new();
        TaskCompletionSource<ModelsResponseDto> snapshot = NewCompletion<ModelsResponseDto>();
        context.Snapshot = token => snapshot.Task.WaitAsync(token);
        context.Properties = (_, _) => Task.FromResult(JsonResponse(latestStatus == "sleeping" ? "{\"is_sleeping\":true}" : "{}"));
        await using LLamaServer server = await context.ConnectAsync();
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        ConcurrentQueue<ModelStatus> discoveredStatus = new();
        server.ModelsChanged += (_, args) => discoveredStatus.Enqueue(args.AddedModels.Single().Status);
        context.Streams[0].Publish("""{"event":"models_reload"}""");
        await UntilAsync(() => context.ModelRequests == 3);
        context.Streams[0].Lifecycle("gamma", latestStatus == "loaded" ? "unloaded" : "loaded");
        context.Streams[0].Lifecycle("gamma", latestStatus);
        context.Streams[0].Lifecycle("beta", "loading");
        await UntilAsync(() => server.Models[1].Status == ModelStatus.Loading);
        string snapshotStatus = latestStatus == "loaded" ? "unloaded" : "loaded";
        ModelsResponseDto listed = new() { Data = [Dto("alpha"), Dto("beta"), Dto("gamma", snapshotStatus)] };
        context.Snapshot = _ => Task.FromResult(new ModelsResponseDto { Data = [Dto("alpha"), Dto("beta"), Dto("gamma", latestStatus)] });
        snapshot.SetResult(listed);
        await UntilAsync(() => context.ModelRequests == 4 && context.Clock.ActiveTimers == 0);
        Model gamma = server.Models.Single(model => model.Id == "gamma");
        Assert.AreEqual(Model.ConvertStatus(latestStatus), gamma.Status);
        Assert.AreEqual(latestStatus == "loaded" ? ModelStatus.Loading : Model.ConvertStatus(latestStatus), discoveredStatus.Single());
        Assert.AreEqual(latestStatus == "loaded" ? 2 : latestStatus == "sleeping" ? 1 : 0, context.PropertyRequests);
        Assert.AreEqual(1, changes.Count);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RemovedInstanceRefreshCannotAffectRediscoveredId(bool fail)
    {
        using Context context = new();
        TaskCompletionSource<HttpResponseMessage> stale = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource<HttpResponseMessage> fresh = NewCompletion<HttpResponseMessage>();
        TaskCompletionSource canceled = NewSignal();
        context.Properties = async (_, token) =>
        {
            using CancellationTokenRegistration registration = token.Register(() => canceled.TrySetResult());
            return await stale.Task; // Intentionally ignores cancellation to exercise late results.
        };
        await using LLamaServer server = await context.ConnectAsync();
        Model old = server.Models[0];
        Task oldLoad = old.LoadAsync();
        context.Streams[0].Lifecycle("alpha", "loaded");
        await UntilAsync(() => context.PropertyRequests == 1);
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        context.Streams[0].Publish("""{"event":"model_remove","model":"alpha"}""");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => oldLoad.WaitAsync(Watchdog));
        await canceled.Task.WaitAsync(Watchdog);
        context.Properties = (_, token) => fresh.Task.WaitAsync(token);
        context.Snapshot = _ => Task.FromResult(Registry("alpha", "beta"));
        await ReloadAsync(context, waitForIdle: false);
        await UntilAsync(() => changes.Count == 2);
        Model replacement = server.Models.Single(model => model.Id == "alpha");
        Assert.AreNotSame(old, replacement);
        Assert.IsTrue(old.Equals(replacement));
        Task replacementLoad = replacement.LoadAsync();
        context.Streams[0].Lifecycle("alpha", "loaded");
        await UntilAsync(() => context.PropertyRequests == 2);
        stale.SetResult(JsonResponse("{\"total_slots\":1}", fail ? HttpStatusCode.InternalServerError : HttpStatusCode.OK));
        await UntilAsync(() => context.Clock.ActiveTimers == 1);
        Assert.AreEqual(ModelStatus.Loading, replacement.Status);
        Assert.AreEqual(ModelStatus.Unknown, old.Status);
        Assert.AreEqual(0, replacement.TotalSlots);
        Assert.IsFalse(replacementLoad.IsCompleted);
        fresh.SetResult(JsonResponse("{\"total_slots\":9}"));
        await replacementLoad.WaitAsync(Watchdog);
        await UntilAsync(() => context.Clock.ActiveTimers == 0);
        Assert.AreEqual(9, replacement.TotalSlots);
        Assert.AreEqual(0, old.TotalSlots);
        Assert.AreEqual(2, changes.Count);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    public async Task SubscribersRunInOrderAndFailuresDoNotStopNotificationsOrLifecycleProcessing()
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        ConcurrentQueue<int> calls = new();
        server.ModelsChanged += (_, _) =>
        {
            calls.Enqueue(1);
            throw new InvalidOperationException("subscriber failed");
        };
        server.ModelsChanged += (_, _) => calls.Enqueue(2);
        context.Snapshot = _ => Task.FromResult(Registry("alpha", "beta", "gamma"));
        await ReloadAsync(context);
        context.Streams[0].Publish("""{"event":"model_remove","model":"gamma"}""");
        await UntilAsync(() => calls.Count == 4);
        Task load = server.Models[0].LoadAsync();
        context.Streams[0].Lifecycle("alpha", "loaded");
        await load.WaitAsync(Watchdog);
        CollectionAssert.AreEqual(new[] { 1, 2, 1, 2 }, calls.ToArray());
        Assert.IsNull(server.EventFailure);
        Assert.IsFalse(server.EventProcessingTask.IsCompleted);
    }

    [TestMethod]
    public async Task MalformedSnapshotDoesNotPartiallyCommitOrNotify()
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        IReadOnlyList<Model> before = server.Models;
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        ModelsResponseDto malformed = Registry("beta", "gamma");
        malformed.Data.Add(new ModelDto { Id = "invalid", Status = null! });
        context.Snapshot = _ => Task.FromResult(malformed);
        context.Streams[0].Publish("""{"event":"models_reload"}""");
        await server.EventProcessingTask.WaitAsync(Watchdog);
        Assert.IsInstanceOfType<System.Text.Json.JsonException>(server.EventFailure);
        Assert.AreSame(before, server.Models);
        CollectionAssert.AreEqual(new[] { "alpha", "beta" }, server.Models.Select(model => model.Id).ToArray());
        Assert.AreEqual(0, changes.Count);
    }

    [TestMethod]
    public async Task ConcurrentSnapshotReadsAndShutdownAreSafeDuringMembershipChanges()
    {
        using Context context = new();
        LLamaServer server = await context.ConnectAsync();
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        using CancellationTokenSource reading = new();
        Task[] readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!reading.IsCancellationRequested)
            {
                IReadOnlyList<Model> snapshot = server.Models;
                Assert.AreEqual(snapshot.Count, snapshot.Count());
                Assert.AreEqual(snapshot.Count, snapshot.Select(model => model.Id).Distinct(StringComparer.Ordinal).Count());
                await Task.Yield();
            }
        })).ToArray();
        try
        {
            for (int i = 0; i < 20; i++)
            {
                context.Snapshot = _ => Task.FromResult(Registry("beta", $"model-{i}"));
                await ReloadAsync(context);
            }

            int notifications = changes.Count;
            TaskCompletionSource snapshotStarted = NewSignal();
            context.Snapshot = async token =>
            {
                snapshotStarted.TrySetResult();
                return await NewCompletion<ModelsResponseDto>().Task.WaitAsync(token);
            };
            context.Streams[0].Publish("""{"event":"models_reload"}""");
            await snapshotStarted.Task.WaitAsync(Watchdog);
            await server.DisposeAsync().AsTask().WaitAsync(Watchdog);
            Assert.AreEqual(notifications, changes.Count);
            Assert.AreEqual(0, context.Clock.ActiveTimers);
            Assert.IsTrue(context.Streams[0].Disposed);
            Assert.IsNull(server.EventFailure);
        }
        finally
        {
            reading.Cancel();
            await Task.WhenAll(readers).WaitAsync(Watchdog);
            await server.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task EventArgsCopyTheirInputs()
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        List<Model> added = [server.Models[0]], removed = [server.Models[1]];
        ModelsChangedEventArgs args = new(added, removed);
        added.Clear();
        removed.Clear();
        Assert.AreSame(server.Models[0], args.AddedModels.Single());
        Assert.AreSame(server.Models[1], args.RemovedModels.Single());
    }

    [TestMethod]
    public async Task SingleModelSnapshotsUseExactRegistryIdsAndPreserveNormalizedPublicIds()
    {
        using Context context = new() { RouterMode = false, Initial = Registry("path/test-model.gguf") };
        await using LLamaServer server = await context.ConnectAsync();
        Model old = server.Models.Single();
        Assert.AreEqual("test-model", old.Id);
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        context.Snapshot = _ => Task.FromResult(Registry("path/test-model.gguf"));
        await ReloadAsync(context);
        Assert.AreSame(old, server.Models.Single());
        Assert.AreEqual(0, changes.Count);

        context.Streams[0].Lifecycle("path/test-model.gguf", "loaded");
        await UntilAsync(() => old.Status == ModelStatus.Loaded);
        context.Snapshot = _ => Task.FromResult(Registry("path/embedding-model.gguf"));
        await ReloadAsync(context);
        Assert.AreEqual(1, changes.Count);
        Model replacement = server.Models.Single();
        Assert.AreEqual("embedding-model", replacement.Id);
        Assert.IsInstanceOfType<EmbeddingModel>(replacement);
        Assert.AreSame(old, changes.Single().RemovedModels.Single());

        context.Streams[0].Publish("""{"event":"model_remove","model":"path/embedding-model.gguf"}""");
        await UntilAsync(() => changes.Count == 2);
        Assert.AreEqual(0, server.Models.Count);
        Assert.AreEqual(ModelStatus.Unknown, replacement.Status);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    public async Task UnknownModelAbsentFromSnapshotDoesNotCreateAnInstanceOrStartPolling()
    {
        using Context context = new();
        await using LLamaServer server = await context.ConnectAsync();
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        context.Streams[0].Lifecycle("not-listed", "loaded");
        await UntilAsync(() => context.ModelRequests == 3 && context.Clock.ActiveTimers == 0);
        Assert.AreEqual(2, server.Models.Count);
        Assert.AreEqual(0, changes.Count);
        context.Clock.Advance(TimeSpan.FromHours(1));
        Assert.AreEqual(3, context.ModelRequests);
        Assert.AreEqual(0, context.PropertyRequests);
        Assert.IsNull(server.EventFailure);
    }

    [TestMethod]
    public async Task ReloadRefreshesRetainedLoadedPropertiesWithoutMembershipNotification()
    {
        using Context context = new() { Initial = Models("loaded") };
        await using LLamaServer server = await context.ConnectAsync();
        Model alpha = server.Models[0];
        Assert.AreEqual(1, context.PropertyRequests);
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        TaskCompletionSource<HttpResponseMessage> properties = NewCompletion<HttpResponseMessage>();
        context.Properties = (_, token) => properties.Task.WaitAsync(token);
        context.Snapshot = _ => Task.FromResult(Models("loaded"));
        context.Streams[0].Publish("""{"event":"models_reload"}""");
        await UntilAsync(() => context.PropertyRequests == 2);
        Assert.AreEqual(ModelStatus.Loading, alpha.Status);
        Assert.AreEqual(0, changes.Count);
        properties.SetResult(JsonResponse("{\"total_slots\":11}"));
        await UntilAsync(() => context.Clock.ActiveTimers == 0);
        Assert.AreEqual(ModelStatus.Loaded, alpha.Status);
        Assert.AreEqual(11, alpha.TotalSlots);
        Assert.AreSame(alpha, server.Models[0]);
        Assert.AreEqual(0, changes.Count);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(2)]
    public async Task SingleModelReconciliationRejectsInvalidCountsWithoutChangingMembership(int count)
    {
        using Context context = new() { RouterMode = false, Initial = Registry("model.gguf") };
        await using LLamaServer server = await context.ConnectAsync();
        IReadOnlyList<Model> before = server.Models;
        ConcurrentQueue<ModelsChangedEventArgs> changes = Subscribe(server);
        context.Snapshot = _ => Task.FromResult(Registry(Enumerable.Range(0, count).Select(i => $"model-{i}").ToArray()));
        context.Streams[0].Publish("""{"event":"models_reload"}""");
        await server.EventProcessingTask.WaitAsync(Watchdog);
        Assert.IsInstanceOfType<InvalidOperationException>(server.EventFailure);
        StringAssert.Contains(server.EventFailure.Message, "Single-model server must list exactly 1 model");
        Assert.AreSame(before, server.Models);
        Assert.AreEqual(0, changes.Count);
    }

    private static ConcurrentQueue<ModelsChangedEventArgs> Subscribe(LLamaServer server)
    {
        ConcurrentQueue<ModelsChangedEventArgs> changes = new();
        server.ModelsChanged += (_, args) => changes.Enqueue(args);
        return changes;
    }

    private static ModelsResponseDto Registry(params string[] ids) => new() { Data = ids.Select(id => Dto(id)).ToList() };
    private static ModelDto Dto(string id, string status = "unloaded") => new() { Id = id, Status = new ModelStatusDto { Value = status } };

    private static async Task ReloadAsync(Context context, bool waitForIdle = true)
    {
        int requests = context.ModelRequests;
        context.Streams[0].Publish("""{"event":"models_reload"}""");
        await UntilAsync(() => context.ModelRequests > requests && (!waitForIdle || context.Clock.ActiveTimers == 0));
    }
}