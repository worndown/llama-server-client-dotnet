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

    private static ModelEventDto CreateLoadedEvent()
    {
        return new ModelEventDto
        {
            Model = "test-model",
            Event = "loaded",
            Data = new LoadedDataDto
            {
                Status = "loaded",
                Info = new ModelInfoDto
                {
                    Id = "test-model",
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

        public void Publish(ModelEventDto message)
        {
            Assert.IsTrue(this.chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(
                $"data: {JsonSerializer.Serialize(message)}\n\n")));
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
