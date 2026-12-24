using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.DTO;
using LLamaServerClient.Server;
using LLamaServerClient.Transport;

namespace UnitTests;

[TestClass]
public sealed class ModelEventTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    private static readonly string[] UnsupportedEventJson =
    [
        """{"model":"test-model","event":"download_progress","data":{"https://example/model.gguf":{"done":195963406,"total":219307424}}}""",
        """{"model":"test-model","event":"model_memory","data":{"status":"measured","min":{},"max":{},"effective":null}}""",
        """{"model":"test-model","event":"model_memory","data":{"status":"loaded"}}""",
        """{"event":"future_event"}""",
        """{"model":"not-listed","event":"future_event","data":{"status":"unloaded","exit_code":0}}""",
        """{"model":42,"event":"future_event","data":"opaque"}""",
        """{"model":"test-model","event":"loaded","data":{"status":"loaded"}}"""
    ];

    public static IEnumerable<object[]> DocumentedLifecycleData =>
        from eventName in new[] { "model_status", "status_change" }
        from status in new[] { "loaded", "loading", "unloaded", "sleeping", "downloading", "incomplete" }
        from uppercase in new[] { false, true }
        select new object[] { eventName, uppercase ? status.ToUpperInvariant() : status };

    public static IEnumerable<object[]> UnsupportedEventData =>
        UnsupportedEventJson.Select(json => new object[] { json });

    [TestMethod]
    [DynamicData(nameof(DocumentedLifecycleData))]
    public void DocumentedLifecycleStatusesAreRecognizedAndRoundTrip(string eventName, string status)
    {
        string json = JsonSerializer.Serialize(new
        {
            model = "test-model", @event = eventName, data = new { status, exit_code = 0 }
        });
        ModelEventDto message = JsonSerializer.Deserialize<ModelEventDto>(json)!;
        Type expected = Model.ConvertStatus(status) switch
        {
            ModelStatus.Loaded => typeof(LoadedDataDto),
            ModelStatus.Loading => typeof(LoadingDataDto),
            ModelStatus.Unloaded => typeof(UnloadedDataDto),
            ModelStatus.Sleeping => typeof(SleepingDataDto),
            ModelStatus.Downloading => typeof(DownloadingDataDto),
            ModelStatus.Incomplete => typeof(IncompleteDataDto),
            _ => throw new AssertFailedException("Unrecognized documented status.")
        };

        Assert.AreEqual(expected, message.Data!.GetType());
        Assert.AreEqual(status, message.Data.Status);
        ModelEventDto roundTrip = JsonSerializer.Deserialize<ModelEventDto>(JsonSerializer.Serialize(message))!;
        Assert.AreEqual(message, roundTrip);
    }

    [TestMethod]
    [DataRow("status_change", "future_status")]
    [DataRow("model_status", "future_status")]
    [DataRow("status_change", "1")]
    [DataRow("model_status", "5")]
    [DataRow("status_change", "Loaded, Sleeping")]
    [DataRow("model_status", " loaded ")]
    public void UnfamiliarStatusNamesStayUnknownAndRetainPayload(string eventName, string status)
    {
        string json = JsonSerializer.Serialize(new
        {
            model = "test-model", @event = eventName, data = new { status, detail = new { value = 7 } }
        });
        ModelEventDto message = JsonSerializer.Deserialize<ModelEventDto>(json)!;
        Assert.AreEqual(ModelStatus.Unknown, Model.ConvertStatus(status));
        Assert.IsInstanceOfType<UnknownDataDto>(message.Data);
        ModelEventDto roundTrip = JsonSerializer.Deserialize<ModelEventDto>(JsonSerializer.Serialize(message))!;
        UnknownDataDto unknown = (UnknownDataDto)roundTrip.Data!;
        Assert.AreEqual(status, unknown.Status);
        Assert.AreEqual(7, unknown.AdditionalProperties["detail"].GetProperty("value").GetInt32());
    }

    [TestMethod]
    public void LifecycleEnumValuesPreserveCompatibility()
    {
        Assert.AreEqual(0, (int)ModelStatus.Unknown);
        Assert.AreEqual(1, (int)ModelStatus.Loaded);
        Assert.AreEqual(2, (int)ModelStatus.Unloaded);
        Assert.AreEqual(3, (int)ModelStatus.Loading);
        Assert.AreEqual(4, (int)ModelStatus.Downloading);
        Assert.AreEqual(5, (int)ModelStatus.Sleeping);
        Assert.AreEqual(6, (int)ModelStatus.Incomplete);
    }

    [TestMethod]
    [DynamicData(nameof(UnsupportedEventData))]
    public void UnsupportedEventsAreIgnored(string json)
    {
        Assert.IsNull(JsonSerializer.Deserialize<ModelEventDto>(json));
    }

    [TestMethod]
    [DataRow("""{"event":"models_reload"}""", "models_reload", "")]
    [DataRow("""{"event":"models_reload","model":"*","data":null}""", "models_reload", "")]
    [DataRow("""{"event":"model_remove","model":"test-model"}""", "model_remove", "test-model")]
    [DataRow("""{"event":"download_finished"}""", "download_finished", "")]
    [DataRow("""{"event":"download_failed","model":"test-model","data":{"error":"failed"}}""", "download_failed", "")]
    public void RegistryAndDiscoveryEventsDoNotRequireLifecycleData(string json, string eventType, string model)
    {
        ModelEventDto? message = JsonSerializer.Deserialize<ModelEventDto>(json);
        Assert.IsNotNull(message);
        Assert.AreEqual(eventType, message.Event);
        Assert.AreEqual(model, message.Model);
        Assert.IsNull(message.Data);
        ModelEventDto? roundTrip = JsonSerializer.Deserialize<ModelEventDto>(JsonSerializer.Serialize(message));
        Assert.AreEqual(message, roundTrip);
    }

    [TestMethod]
    [DataRow("""{"event":"model_remove"}""")]
    [DataRow("""{"event":"model_remove","model":null}""")]
    [DataRow("""{"event":"model_remove","model":42}""")]
    [DataRow("""{"event":"model_remove","model":" "}""")]
    [DataRow("""{"event":"model_status","model":"","data":{"status":"loaded"}}""")]
    public void TargetedEventsRequireNonemptyModelIds(string json)
    {
        Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Deserialize<ModelEventDto>(json));
    }

    [TestMethod]
    [DataRow("{")]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("{}")]
    [DataRow("""{"event":42}""")]
    [DataRow("""{"event":"model_status","data":{"status":"loading"}}""")]
    [DataRow("""{"model":42,"event":"model_status","data":{"status":"loading"}}""")]
    [DataRow("""{"model":"test-model","event":"model_status"}""")]
    [DataRow("""{"model":"test-model","event":"model_status","data":null}""")]
    [DataRow("""{"model":"test-model","event":"model_status","data":[]}""")]
    [DataRow("""{"model":"test-model","event":"model_status","data":{}}""")]
    [DataRow("""{"model":"test-model","event":"model_status","data":{"status":null}}""")]
    [DataRow("""{"model":"test-model","event":"model_status","data":{"status":42}}""")]
    [DataRow("""{"event":"status_change","data":{"status":"sleeping"}}""")]
    [DataRow("""{"model":"test-model","event":"status_change","data":null}""")]
    [DataRow("""{"model":"test-model","event":"status_change","data":[]}""")]
    [DataRow("""{"model":"test-model","event":"status_change","data":{"status":42}}""")]
    [DataRow("""{"model":"test-model","event":"status_change","data":{}}""")]
    public void InvalidLifecycleEnvelopesAreRejected(string json)
    {
        Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Deserialize<ModelEventDto>(json));
    }

    [TestMethod]
    [DataRow("id")]
    [DataRow("architecture")]
    [DataRow("architecture.input_modalities")]
    [DataRow("architecture.output_modalities")]
    [DataRow("meta")]
    [DataRow("meta.ftype")]
    public void LoadedEventsRejectNullMembersUsedByUpdates(string field)
    {
        JsonNode message = JsonNode.Parse(JsonSerializer.Serialize(CreateLoadedEvent()))!;
        JsonNode info = message["data"]!["info"]!;
        string[] path = field.Split('.');
        JsonNode parent = path.Length == 1 ? info : info[path[0]]!;
        parent[path[^1]] = null;

        JsonException error = Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Deserialize<ModelEventDto>(message.ToJsonString()));
        StringAssert.Contains(error.Message, $"info.{field}");
    }

    [TestMethod]
    [DataRow("loading")]
    [DataRow("loaded")]
    [DataRow("unloaded")]
    public void LifecycleEventsRoundTripDerivedPayloads(string status)
    {
        ModelEventDto original = status switch
        {
            "loading" => new ModelEventDto
            {
                Model = "test-model",
                Event = "model_status",
                Data = new LoadingDataDto
                {
                    Status = status,
                    Progress = new LoadingProgressDto { Stage = "text_model", Current = "text_model", Value = 0.5 }
                }
            },
            "loaded" => CreateLoadedEvent(),
            _ => new ModelEventDto
            {
                Model = "test-model",
                Event = "model_status",
                Data = new UnloadedDataDto { Status = status, ExitCode = 42 }
            }
        };

        ModelEventDto? message = JsonSerializer.Deserialize<ModelEventDto>(JsonSerializer.Serialize(original));

        Assert.IsNotNull(message);
        Assert.AreEqual("test-model", message.Model);
        Assert.AreEqual("model_status", message.Event);
        Assert.IsNotNull(message.Data);
        Assert.IsNotNull(original.Data);
        Assert.AreEqual(status, message.Data.Status);
        Assert.AreEqual(original.Data.GetType(), message.Data.GetType());
        switch (message.Data)
        {
            case LoadingDataDto loading:
                Assert.IsNotNull(loading.Progress);
                Assert.AreEqual("text_model", loading.Progress.Stage);
                Assert.AreEqual("text_model", loading.Progress.Current);
                Assert.AreEqual(0.5, loading.Progress.Value);
                break;
            case LoadedDataDto loaded:
                Assert.IsNotNull(loaded.Info);
                Assert.IsNotNull(loaded.Memory);
                Assert.AreEqual("test-model", loaded.Info.Id);
                Assert.AreEqual("metadata-type", loaded.Info.Meta.FType);
                Assert.AreEqual(4096, loaded.Memory.ContextSize);
                break;
            case UnloadedDataDto unloaded:
                Assert.AreEqual(42, unloaded.ExitCode);
                break;
        }
    }

    [TestMethod]
    [DataRow(true, true, false)]
    [DataRow(true, false, false)]
    [DataRow(false, true, false)]
    [DataRow(false, false, false)]
    [DataRow(true, false, true)]
    [DataRow(false, true, true)]
    [DataRow(false, false, true)]
    public void LoadedEventsAcceptOptionalMetadata(bool includeInfo, bool includeMemory, bool explicitNulls)
    {
        LoadedDataDto original = (LoadedDataDto)CreateLoadedEvent().Data!;
        Dictionary<string, object?> data = new() { ["status"] = "loaded" };
        if (includeInfo || explicitNulls)
        {
            data["info"] = includeInfo ? original.Info : null;
        }

        if (includeMemory || explicitNulls)
        {
            data["memory"] = includeMemory ? original.Memory : null;
        }

        string json = JsonSerializer.Serialize(new { model = "test-model", @event = "model_status", data });
        ModelEventDto? message = JsonSerializer.Deserialize<ModelEventDto>(json);

        Assert.IsNotNull(message);
        Assert.AreEqual("test-model", message.Model);
        Assert.AreEqual("model_status", message.Event);
        Assert.IsInstanceOfType<LoadedDataDto>(message.Data);
        LoadedDataDto loaded = (LoadedDataDto)message.Data;
        Assert.AreEqual("loaded", loaded.Status);
        if (includeInfo)
        {
            Assert.IsNotNull(loaded.Info);
            Assert.AreEqual("test-model", loaded.Info.Id);
            Assert.AreEqual("metadata-type", loaded.Info.Meta.FType);
        }
        else
        {
            Assert.IsNull(loaded.Info);
        }

        if (includeMemory)
        {
            Assert.IsNotNull(loaded.Memory);
            Assert.AreEqual(4096, loaded.Memory.ContextSize);
        }
        else
        {
            Assert.IsNull(loaded.Memory);
        }

        using JsonDocument serialized = JsonDocument.Parse(JsonSerializer.Serialize(message));
        JsonElement serializedData = serialized.RootElement.GetProperty("data");
        Assert.AreEqual(includeInfo, serializedData.TryGetProperty("info", out _));
        Assert.AreEqual(includeMemory, serializedData.TryGetProperty("memory", out _));
    }

    [TestMethod]
    [DataRow("info", "{}")]
    [DataRow("info", "[]")]
    [DataRow("memory", "{}")]
    [DataRow("memory", "[]")]
    [DataRow("memory", """{"n_ctx":"invalid","devices":[]}""")]
    [DataRow("memory", """{"n_ctx":4096,"devices":[{}]}""")]
    public void MalformedSuppliedLoadedMetadataIsRejected(string property, string payload)
    {
        string json = $$$"""{"model":"test-model","event":"model_status","data":{"status":"loaded","{{{property}}}":{{{payload}}}}}""";

        Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Deserialize<ModelEventDto>(json));
    }

    [TestMethod]
    public void UnknownLifecycleStatusPreservesAdditionalPayloadProperties()
    {
        ModelEventDto? message = JsonSerializer.Deserialize<ModelEventDto>(
            """{"model":"test-model","event":"model_status","data":{"status":"future_status","detail":{"value":7}}}""");

        Assert.IsNotNull(message);
        Assert.IsInstanceOfType<UnknownDataDto>(message.Data);
        UnknownDataDto unknown = (UnknownDataDto)message.Data;
        Assert.AreEqual("future_status", unknown.Status);
        Assert.AreEqual(7, unknown.AdditionalProperties["detail"].GetProperty("value").GetInt32());
    }

    [TestMethod]
    public void NullModelEventSerializesAsJsonNull()
    {
        Assert.AreEqual("null", JsonSerializer.Serialize<ModelEventDto?>(null));
    }

    [TestMethod]
    public void NullPayloadCannotBeSerialized()
    {
        ModelEventDto message = new() { Model = "test-model", Event = "model_status", Data = null! };

        Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Serialize(message));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task MixedSseEventsOnlyCompleteOperationOnLifecycleNotification(bool load)
    {
        using CancellationTokenSource watchdog = new(Watchdog);
        await using EventStream events = new();
        TaskCompletionSource barrierPropsRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<HttpResponseMessage> barrierPropsResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int operationRequests = 0;
        int modelPropsRequests = 0;
        using HttpClient httpClient = new(new TestHttpMessageHandler((request, token) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/props" when request.RequestUri.Query.Length == 0:
                    return Task.FromResult(JsonResponse("{\"role\":\"router\"}"));
                case "/models":
                    return Task.FromResult(JsonResponse(JsonSerializer.Serialize(new ModelsResponseDto
                    {
                        Data =
                        [
                            new ModelDto
                            {
                                Id = "test-model",
                                Status = new ModelStatusDto { Value = load ? "unloaded" : "loaded" }
                            },
                            new ModelDto
                            {
                                Id = "barrier-model",
                                Status = new ModelStatusDto { Value = "unloaded" }
                            }
                        ]
                    })));
                case "/models/sse":
                    HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new StreamContent(events) };
                    response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                    return Task.FromResult(response);
                case "/models/load":
                case "/models/unload":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    Assert.AreEqual(load ? "/models/load" : "/models/unload", request.RequestUri.AbsolutePath);
                    Interlocked.Increment(ref operationRequests);
                    return Task.FromResult(JsonResponse("{\"success\":true}"));
                case "/props" when request.RequestUri.Query == "?model=barrier-model":
                    barrierPropsRequested.SetResult();
                    return barrierPropsResponse.Task.WaitAsync(token);
                case "/props":
                    Assert.AreEqual("?model=test-model", request.RequestUri.Query);
                    Interlocked.Increment(ref modelPropsRequests);
                    return Task.FromResult(JsonResponse("{}"));
                default:
                    throw new AssertFailedException($"Unexpected request: {request.RequestUri}.");
            }
        }));

        using LLamaServer server = await LLamaServer.ConnectAsync(
            new Uri("http://localhost/"), httClient: httpClient).WaitAsync(Watchdog);
        int initialModelPropsRequests = Volatile.Read(ref modelPropsRequests);
        Model model = server.Models.Single(model => model.Id == "test-model");
        ModelStatus initialStatus = load ? ModelStatus.Unloaded : ModelStatus.Loaded;
        await events.ReadStarted.Task.WaitAsync(Watchdog);
        Task operation = load ? model.LoadAsync(watchdog.Token) : model.UnloadAsync(watchdog.Token);
        Assert.IsFalse(operation.IsCompleted);

        foreach (string json in UnsupportedEventJson)
        {
            events.Publish(json);
        }

        events.Publish(CreateLoadedEvent() with { Event = "future_event" });

        // A second model's property request confirms all preceding events have been processed.
        events.Publish(CreateLoadedEvent("barrier-model"));
        await barrierPropsRequested.Task.WaitAsync(Watchdog);

        Assert.AreEqual(initialStatus, model.Status);
        Assert.AreEqual(initialModelPropsRequests, Volatile.Read(ref modelPropsRequests));
        Assert.AreEqual(1, Volatile.Read(ref operationRequests));
        Assert.IsFalse(operation.IsCompleted);

        barrierPropsResponse.SetResult(JsonResponse("{}"));
        events.Publish(load
            ? CreateLoadedEvent()
            : new ModelEventDto
            {
                Model = "test-model",
                Event = "model_status",
                Data = new UnloadedDataDto { Status = "unloaded", ExitCode = 0 }
            });
        await operation.WaitAsync(Watchdog);

        Assert.AreEqual(load ? ModelStatus.Loaded : ModelStatus.Unloaded, model.Status);
        Assert.AreEqual(initialModelPropsRequests + (load ? 1 : 0), Volatile.Read(ref modelPropsRequests));
        events.Complete();
        await events.EndOfStreamReached.Task.WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow(false, false, true)]
    [DataRow(false, true, true)]
    [DataRow(true, true, true)]
    [DataRow(false, false, false)]
    [DataRow(false, true, false)]
    [DataRow(true, true, false)]
    public async Task LoadedSseEventWaitsForPropertiesBeforeCompletingLoad(
        bool initiallyLoaded, bool eventBeforeLoad, bool includeMetadata)
    {
        using CancellationTokenSource watchdog = new(Watchdog);
        await using EventStream events = new();
        TaskCompletionSource propsRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<HttpResponseMessage> propsResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int loadRequests = 0;
        int modelPropsRequests = 0;
        using HttpClient httpClient = new(new TestHttpMessageHandler((request, token) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/props" when request.RequestUri.Query.Length == 0:
                    return Task.FromResult(JsonResponse("{\"role\":\"router\"}"));
                case "/models":
                    return Task.FromResult(JsonResponse(JsonSerializer.Serialize(new ModelsResponseDto
                    {
                        Data =
                        [
                            new ModelDto
                            {
                                Id = "test-model",
                                Status = new ModelStatusDto { Value = initiallyLoaded ? "loaded" : "unloaded" }
                            }
                        ]
                    })));
                case "/models/sse":
                    HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new StreamContent(events) };
                    response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                    return Task.FromResult(response);
                case "/models/load":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    Interlocked.Increment(ref loadRequests);
                    return Task.FromResult(JsonResponse("{\"success\":true}"));
                case "/models/unload":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    return Task.FromResult(JsonResponse("{\"success\":true}"));
                case "/props":
                    Assert.AreEqual("?model=test-model", request.RequestUri.Query);
                    if (Interlocked.Increment(ref modelPropsRequests) == 1 && initiallyLoaded)
                    {
                        return Task.FromResult(JsonResponse("{}"));
                    }

                    propsRequested.SetResult();
                    return propsResponse.Task.WaitAsync(token);
                default:
                    throw new AssertFailedException($"Unexpected request: {request.RequestUri}.");
            }
        }));

        using LLamaServer server = await LLamaServer.ConnectAsync(
            new Uri("http://localhost/"), httClient: httpClient).WaitAsync(Watchdog);
        int initialModelPropsRequests = Volatile.Read(ref modelPropsRequests);
        Model model = server.Models.Single();
        SamplingSettings? initialSamplingSettings = model.SamplingSettings;
        Assert.AreEqual(initiallyLoaded ? ModelStatus.Loaded : ModelStatus.Unloaded, model.Status);
        await events.ReadStarted.Task.WaitAsync(Watchdog);
        string loadedEvent = includeMetadata
            ? JsonSerializer.Serialize(CreateLoadedEvent())
            : """{"model":"test-model","event":"model_status","data":{"status":"loaded"}}""";

        if (eventBeforeLoad)
        {
            events.Publish(loadedEvent);
            await propsRequested.Task.WaitAsync(Watchdog);
        }

        // The synchronous HTTP response makes returning from the invocation a barrier after validation.
        Task operation = await Task.Factory.StartNew(
            () => model.LoadAsync(watchdog.Token),
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default).WaitAsync(Watchdog);

        if (!eventBeforeLoad)
        {
            events.Publish(loadedEvent);
            await propsRequested.Task.WaitAsync(Watchdog);
        }

        Assert.AreEqual(1, Volatile.Read(ref loadRequests));
        Assert.AreEqual(ModelStatus.Loading, model.Status);
        Assert.AreEqual(includeMetadata ? 4096 : 0, model.ContextLength);
        Assert.AreEqual(includeMetadata ? 8192 : 0, model.MaxContextLength);
        Assert.AreEqual(includeMetadata ? "metadata-type" : string.Empty, model.FType);
        Assert.AreSame(initialSamplingSettings, model.SamplingSettings);
        Assert.AreEqual(initialModelPropsRequests + 1, Volatile.Read(ref modelPropsRequests));
        Assert.IsFalse(operation.IsCompleted);

        propsResponse.SetResult(JsonResponse("""
                                             {
                                               "total_slots": 3,
                                               "model_ftype": "props-type",
                                               "media_marker": "<media>",
                                               "default_generation_settings": { "params": { "temperature": 0.25 } },
                                               "modalities": { "vision": true },
                                               "chat_template_caps": { "supports_tools": true, "reasoning_effort_levels": ["low", "high"] }
                                             }
                                             """));
        await operation.WaitAsync(Watchdog);

        Assert.AreEqual(ModelStatus.Loaded, model.Status);
        Assert.AreEqual(3, model.TotalSlots);
        Assert.AreEqual("props-type", model.FType);
        Assert.AreEqual("<media>", model.MediaMarker);
        Assert.AreEqual(ModelModalities.Text | ModelModalities.Image, model.InputModalities);
        Assert.IsNotNull(model.SamplingSettings);
        Assert.AreEqual(0.25f, model.SamplingSettings.Temperature);
        Assert.AreEqual(ModelCapabilities.Tools, model.Capabilities);
        CollectionAssert.AreEqual(new[] { "low", "high" }, model.ReasoningEfforts.ToArray());

        Task unload = model.UnloadAsync(watchdog.Token);
        Assert.IsFalse(unload.IsCompleted);
        events.Publish("""{"model":"test-model","event":"model_status","data":{"status":"unloaded","exit_code":0}}""");
        await unload.WaitAsync(Watchdog);
        Assert.AreEqual(ModelStatus.Unloaded, model.Status);

        events.Complete();
        await events.EndOfStreamReached.Task.WaitAsync(Watchdog);
    }

    [TestMethod]
    public void UpdatingLoadedMetadataDoesNotPublishStatus()
    {
        using RestClient client = new(new Uri("http://localhost/"), null);
        Model model = new ChatCompletionModel("test-model", client);
        model.SetModelStatus(ModelStatus.Loading);
        LoadedDataDto data = (LoadedDataDto)CreateLoadedEvent().Data!;

        model.UpdateLoadedModel(data);

        Assert.AreEqual(ModelStatus.Loading, model.Status);
        Assert.IsNotNull(data.Info);
        Assert.AreEqual(ModelModalities.Text, model.InputModalities);
        Assert.AreEqual(ModelModalities.Text, model.OutputModalities);
        AssertModelMetadata(model, data.Info.Meta);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void LoadedEventWithoutInfoPreservesKnownMetadataWithoutPublishingStatus(bool includeMemory)
    {
        using RestClient client = new(new Uri("http://localhost/"), null);
        Model model = new ChatCompletionModel("test-model", client);
        LoadedDataDto data = (LoadedDataDto)CreateLoadedEvent().Data!;
        Assert.IsNotNull(data.Info);
        model.SetModelInfo(new ModelDto
        {
            Id = "test-model",
            Architecture = new ModelArchitectureDto
            {
                InputModalities = ["text", "image"],
                OutputModalities = ["audio"]
            },
            Metadata = data.Info.Meta,
            Status = new ModelStatusDto { Value = "loading" }
        });

        model.UpdateLoadedModel(data with { Info = null, Memory = includeMemory ? data.Memory : null });

        Assert.AreEqual(ModelStatus.Loading, model.Status);
        Assert.AreEqual(ModelModalities.Text | ModelModalities.Image, model.InputModalities);
        Assert.AreEqual(ModelModalities.Audio, model.OutputModalities);
        AssertModelMetadata(model, data.Info.Meta);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void LoadedEventWithoutInfoPreservesUninitializedDefaults(bool includeMemory)
    {
        using RestClient client = new(new Uri("http://localhost/"), null);
        Model model = new ChatCompletionModel("test-model", client);
        LoadedDataDto data = (LoadedDataDto)CreateLoadedEvent().Data!;

        model.UpdateLoadedModel(data with { Info = null, Memory = includeMemory ? data.Memory : null });

        Assert.AreEqual(ModelStatus.Unknown, model.Status);
        Assert.AreEqual(ModelModalities.Unknown, model.InputModalities);
        Assert.AreEqual(ModelModalities.Unknown, model.OutputModalities);
        Assert.AreEqual(0, model.MaxContextLength);
        Assert.AreEqual(0, model.ContextLength);
        Assert.AreEqual(0, model.EmbeddingDimensions);
        Assert.AreEqual(0L, model.TotalParameters);
        Assert.AreEqual(0L, model.Size);
        Assert.AreEqual(0, model.VocabSize);
        Assert.AreEqual(ModelVocabType.None, model.VocabType);
        Assert.AreEqual(string.Empty, model.FType);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void InvalidLoadedStatusIsRejectedWithoutPublishingOrUpdatingMetadata(bool includeInfo)
    {
        using RestClient client = new(new Uri("http://localhost/"), null);
        Model model = new ChatCompletionModel("test-model", client);
        model.SetModelStatus(ModelStatus.Loading);
        LoadedDataDto data = (LoadedDataDto)CreateLoadedEvent().Data!;

        InvalidOperationException error = Assert.ThrowsExactly<InvalidOperationException>(() => model.UpdateLoadedModel(data with { Status = "unloaded", Info = includeInfo ? data.Info : null }));

        Assert.AreEqual("Unexpected status 'Unloaded', expected status is 'Loaded'.", error.Message);
        Assert.AreEqual(ModelStatus.Loading, model.Status);
        Assert.AreEqual(0, model.ContextLength);
    }

    private static void AssertModelMetadata(Model model, ModelMetadataDto expected)
    {
        Assert.AreEqual(expected.MaxContextSize, model.MaxContextLength);
        Assert.AreEqual(expected.ContextSize, model.ContextLength);
        Assert.AreEqual(expected.EmbeddingDimensions, model.EmbeddingDimensions);
        Assert.AreEqual(expected.TotalParameters, model.TotalParameters);
        Assert.AreEqual(expected.Size, model.Size);
        Assert.AreEqual(expected.VocabSize, model.VocabSize);
        Assert.AreEqual((ModelVocabType)expected.VocabType, model.VocabType);
        Assert.AreEqual(expected.FType, model.FType);
    }

    private static HttpResponseMessage JsonResponse(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
    }

    private static ModelEventDto CreateLoadedEvent(string model = "test-model")
    {
        return new ModelEventDto
        {
            Model = model,
            Event = "model_status",
            Data = new LoadedDataDto
            {
                Status = "loaded",
                Info = new ModelInfoDto
                {
                    Id = model,
                    Aliases = [],
                    Tags = [],
                    Object = "model",
                    Created = 0,
                    OwnedBy = "test",
                    Architecture = new ModelArchitectureDto
                    {
                        InputModalities = ["text"],
                        OutputModalities = ["text"]
                    },
                    Meta = new ModelMetadataDto
                    {
                        VocabType = 1,
                        VocabSize = 32000,
                        ContextSize = 4096,
                        MaxContextSize = 8192,
                        EmbeddingDimensions = 1024,
                        TotalParameters = 1_000_000,
                        Size = 2_000_000,
                        FType = "metadata-type"
                    }
                },
                Memory = new ModelMemoryDto { ContextSize = 4096, Devices = [] }
            }
        };
    }

    private sealed class EventStream : Stream
    {
        private readonly Channel<byte[]> chunks = Channel.CreateUnbounded<byte[]>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

        private byte[] current = [];
        private int position;

        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource EndOfStreamReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public void Publish(ModelEventDto message) => this.Publish(JsonSerializer.Serialize(message));

        public void Publish(string json)
        {
            Assert.IsTrue(this.chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(
                $"data: {json}\n\n")));
        }

        public void Complete() => this.chunks.Writer.TryComplete();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            this.ReadStarted.TrySetResult();
            if (this.position == this.current.Length)
            {
                try
                {
                    this.current = await this.chunks.Reader.ReadAsync(cancellationToken);
                    this.position = 0;
                }
                catch (ChannelClosedException)
                {
                    this.EndOfStreamReached.TrySetResult();
                    return 0;
                }
            }

            int count = Math.Min(buffer.Length, this.current.Length - this.position);
            this.current.AsMemory(this.position, count).CopyTo(buffer);
            this.position += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => this.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                this.Complete();
            }

            base.Dispose(disposing);
        }
    }
}