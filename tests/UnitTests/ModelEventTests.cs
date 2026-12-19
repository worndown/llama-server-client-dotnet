using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using LLamaServerClient;
using LLamaServerClient.DTO;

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
        """{"model":"test-model","event":"model_remove"}""",
        """{"model":"*","event":"models_reload"}""",
        """{"event":"models_reload","data":null}""",
        """{"event":"future_event"}""",
        """{"model":"not-listed","event":"future_event","data":{"status":"unloaded","exit_code":0}}""",
        """{"model":42,"event":"future_event","data":"opaque"}""",
        """{"model":"test-model","event":"loaded","data":{"status":"loaded"}}"""
    ];

    public static IEnumerable<object[]> UnsupportedEventData =>
        UnsupportedEventJson.Select(json => new object[] { json });

    [TestMethod]
    [DynamicData(nameof(UnsupportedEventData))]
    public void UnsupportedEventsAreIgnored(string json)
    {
        Assert.IsNull(JsonSerializer.Deserialize<ModelEventDto>(json));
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
    public void InvalidLifecycleEnvelopesAreRejected(string json)
    {
        Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Deserialize<ModelEventDto>(json));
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
        Assert.AreEqual(0, Volatile.Read(ref modelPropsRequests));
        Assert.AreEqual(1, Volatile.Read(ref operationRequests));
        Assert.IsFalse(operation.IsCompleted);

        barrierPropsResponse.SetResult(JsonResponse("{}"));
        events.Publish(load ? CreateLoadedEvent() : new ModelEventDto
        {
            Model = "test-model",
            Event = "model_status",
            Data = new UnloadedDataDto { Status = "unloaded", ExitCode = 0 }
        });
        await operation.WaitAsync(Watchdog);

        Assert.AreEqual(load ? ModelStatus.Loaded : ModelStatus.Unloaded, model.Status);
        Assert.AreEqual(load ? 1 : 0, Volatile.Read(ref modelPropsRequests));
        events.Complete();
        await events.EndOfStreamReached.Task.WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task LoadedSseEventWaitsForPropertiesBeforeCompletingLoad(bool initiallyLoaded, bool eventBeforeLoad)
    {
        using CancellationTokenSource watchdog = new(Watchdog);
        await using EventStream events = new();
        TaskCompletionSource propsRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<HttpResponseMessage> propsResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int loadRequests = 0;
        using HttpClient httpClient = new(new TestHttpMessageHandler((request, token) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/props" when request.RequestUri.Query.Length == 0:
                    return Task.FromResult(JsonResponse("{\"role\":\"router\"}"));
                case "/models":
                    return Task.FromResult(JsonResponse(JsonSerializer.Serialize(new ModelsResponseDto
                    {
                        Data = [new ModelDto
                        {
                            Id = "test-model",
                            Status = new ModelStatusDto { Value = initiallyLoaded ? "loaded" : "unloaded" }
                        }]
                    })));
                case "/models/sse":
                    HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new StreamContent(events) };
                    response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                    return Task.FromResult(response);
                case "/models/load":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    Interlocked.Increment(ref loadRequests);
                    return Task.FromResult(JsonResponse("{\"success\":true}"));
                case "/props":
                    Assert.AreEqual("?model=test-model", request.RequestUri.Query);
                    propsRequested.SetResult();
                    return propsResponse.Task.WaitAsync(token);
                default:
                    throw new AssertFailedException($"Unexpected request: {request.RequestUri}.");
            }
        }));

        using LLamaServer server = await LLamaServer.ConnectAsync(
            new Uri("http://localhost/"), httClient: httpClient).WaitAsync(Watchdog);
        Model model = server.Models.Single();
        Assert.AreEqual(initiallyLoaded ? ModelStatus.Loaded : ModelStatus.Unloaded, model.Status);
        await events.ReadStarted.Task.WaitAsync(Watchdog);

        if (eventBeforeLoad)
        {
            events.Publish(CreateLoadedEvent());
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
            events.Publish(CreateLoadedEvent());
            await propsRequested.Task.WaitAsync(Watchdog);
        }

        Assert.AreEqual(1, Volatile.Read(ref loadRequests));
        Assert.AreEqual(ModelStatus.Loading, model.Status);
        Assert.AreEqual(4096, model.ContextLength);
        Assert.AreEqual(8192, model.MaxContextLength);
        Assert.AreEqual("metadata-type", model.FType);
        Assert.IsNull(model.SamplingSettings);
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

        events.Complete();
        await events.EndOfStreamReached.Task.WaitAsync(Watchdog);
    }

    [TestMethod]
    public void UpdatingLoadedMetadataDoesNotPublishStatus()
    {
        using RestClient client = new(new Uri("http://localhost/"), null);
        Model model = new ChatCompletionModel("test-model", client);
        model.SetModelStatus(ModelStatus.Loading);

        model.UpdateLoadedModel((LoadedDataDto)CreateLoadedEvent().Data);

        Assert.AreEqual(ModelStatus.Loading, model.Status);
        Assert.AreEqual(4096, model.ContextLength);
        Assert.AreEqual("metadata-type", model.FType);
    }

    [TestMethod]
    public void InvalidLoadedStatusIsRejectedWithoutPublishingOrUpdatingMetadata()
    {
        using RestClient client = new(new Uri("http://localhost/"), null);
        Model model = new ChatCompletionModel("test-model", client);
        model.SetModelStatus(ModelStatus.Loading);
        LoadedDataDto data = (LoadedDataDto)CreateLoadedEvent().Data;

        InvalidOperationException error = Assert.ThrowsExactly<InvalidOperationException>(
            () => model.UpdateLoadedModel(data with { Status = "unloaded" }));

        Assert.AreEqual("Unexpected status 'Unloaded', expected status is 'Loaded'.", error.Message);
        Assert.AreEqual(ModelStatus.Loading, model.Status);
        Assert.AreEqual(0, model.ContextLength);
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
