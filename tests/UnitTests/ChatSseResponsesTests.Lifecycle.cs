using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLamaServerClient;
using LLamaServerClient.DTO;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatSseResponsesTests
{
    [TestMethod]
    public void NullInputAndInvalidConversationAreValidatedImmediatelyWithoutOpeningTransport()
    {
        using Context context = new();

        ArgumentNullException error = Assert.ThrowsExactly<ArgumentNullException>(() => context.Model.GetStreamingResponseAsync(null!));
        Assert.AreEqual("messages", error.ParamName);
        Assert.ThrowsExactly<ArgumentException>(() => context.Model.GetStreamingResponseAsync([]));
        Assert.ThrowsExactly<ArgumentException>(() => context.Model.GetStreamingResponseAsync([null!]));
        Assert.ThrowsExactly<ArgumentException>(() => context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { ModelId = "other" }));
        Assert.ThrowsExactly<NotSupportedException>(() => context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { Reasoning = new ReasoningOptions { Output = ReasoningOutput.Summary } }));
        Assert.AreEqual(0, context.RequestCount);
    }

    [TestMethod]
    public async Task InputIsEnumeratedOnceAndSnapshottedBeforeLazyTransportAndUnusedEnumeratorDisposal()
    {
        using Context context = new();
        List<AIContent> contents = [new TextContent("original")];
        ChatMessage message = new(ChatRole.User, contents) { AuthorName = "user" };
        int enumerations = 0;

        IEnumerable<ChatMessage> Messages()
        {
            Assert.AreEqual(1, ++enumerations);
            yield return message;
        }

        int factoryCalls = 0;
        JsonObject raw = new() { ["native"] = JsonNode.Parse("""{"values":[1]}""") };
        ChatOptions options = new()
        {
            Instructions = "original instructions", Temperature = 0.25f,
            RawRepresentationFactory = _ =>
            {
                factoryCalls++;
                return raw;
            },
            Reasoning = new ReasoningOptions { Output = ReasoningOutput.None }
        };
        IAsyncEnumerable<ChatResponseUpdate> stream = context.Model.GetStreamingResponseAsync(Messages(), options);
        Assert.AreEqual(1, enumerations);
        Assert.AreEqual(1, factoryCalls);
        Assert.AreEqual(0, context.RequestCount);
        await using (IAsyncEnumerator<ChatResponseUpdate> unused = stream.GetAsyncEnumerator())
        {
            Assert.AreEqual(0, context.RequestCount);
        }

        Assert.IsFalse(context.Stream.Disposed);
        contents.Clear();
        message.AuthorName = "changed";
        options.Instructions = "changed";
        options.Temperature = 0.75f;
        options.Reasoning.Output = ReasoningOutput.Full;
        raw["native"]!["values"]![0] = 9;
        context.Stream.Publish(Chunk("""{"reasoning_content":"hidden","content":"answer"}""", "stop"));
        context.Stream.Publish("[DONE]");

        ChatResponse response = await stream.ToChatResponseAsync().WaitAsync(Watchdog);

        Assert.AreEqual(1, enumerations);
        Assert.AreEqual(1, factoryCalls);
        Assert.AreEqual(1, context.RequestCount);
        Assert.AreEqual("original instructions", context.Payload.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.AreEqual("original", context.Payload.GetProperty("messages")[1].GetProperty("content").GetString());
        Assert.AreEqual("user", context.Payload.GetProperty("messages")[1].GetProperty("name").GetString());
        Assert.AreEqual(0.25f, context.Payload.GetProperty("temperature").GetSingle());
        Assert.AreEqual(1, context.Payload.GetProperty("native").GetProperty("values")[0].GetInt32());
        Assert.AreEqual("answer", response.Text);
        Assert.IsTrue(response.Messages[0].Contents.All(content => content is TextContent));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ConsumerBreakAndExplicitEarlyDisposalReleaseConnectionAndQueuedOperations(bool consumerBreak)
    {
        using Context context = new();
        context.Stream.Publish(Initial);
        ChatResponseUpdate? retained = null;
        Task? queued = null;
        if (consumerBreak)
        {
            await foreach (ChatResponseUpdate update in context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")]))
            {
                retained = update;
                queued = context.AssertGateAvailableAsync();
                Assert.IsFalse(queued.IsCompleted);
                Assert.IsFalse(context.Stream.Disposed);
                break;
            }
        }
        else
        {
            await using IAsyncEnumerator<ChatResponseUpdate> enumerator = context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")]).GetAsyncEnumerator();
            Assert.IsTrue(await enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog));
            retained = enumerator.Current;
            queued = context.AssertGateAvailableAsync();
            Assert.IsFalse(queued.IsCompleted);
            Assert.IsFalse(context.Stream.Disposed);
            await enumerator.DisposeAsync().AsTask().WaitAsync(Watchdog);
            await enumerator.DisposeAsync().AsTask().WaitAsync(Watchdog);
        }

        Assert.IsTrue(context.Stream.Disposed);
        Assert.IsTrue(context.Content.Disposed);
        await queued!.WaitAsync(Watchdog);
        await context.AssertGateAvailableAsync();
        context.Dispose();
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(Initial), (JsonElement)retained!.RawRepresentation!));
    }

    [TestMethod]
    public async Task ConcurrentStreamsQueueUntilEarlyDisposalThenOpenIndependentConnection()
    {
        using Context context = new();
        context.Stream.Publish(Chunk("""{"content":"first"}"""));
        await using IAsyncEnumerator<ChatResponseUpdate> first = context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "first")]).GetAsyncEnumerator();
        Assert.IsTrue(await first.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        ChatResponseUpdate retained = first.Current;
        using ControlledEventStream nextStream = new();
        using TrackedContent nextContent = new(nextStream);
        context.Respond = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = nextContent });
        Task<ChatResponse> next = context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "second")]).ToChatResponseAsync();
        Assert.IsFalse(next.IsCompleted);
        Assert.AreEqual(1, context.RequestCount);

        await first.DisposeAsync().AsTask().WaitAsync(Watchdog);
        await nextStream.ReadStarted.Task.WaitAsync(Watchdog);
        Assert.IsTrue(context.Stream.Disposed);
        Assert.AreEqual(2, context.RequestCount);
        nextStream.Publish(Chunk("""{"content":"second"}""", "stop"));
        nextStream.Publish("[DONE]");
        Assert.AreEqual("second", (await next.WaitAsync(Watchdog)).Text);
        Assert.IsTrue(nextStream.Disposed);
        Assert.IsTrue(nextContent.Disposed);
        Assert.AreEqual("first", ((JsonElement)retained.RawRepresentation!).GetProperty("choices")[0].GetProperty("delta").GetProperty("content").GetString());
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow("method", "queued")]
    [DataRow("enumeration", "queued")]
    [DataRow("method", "sending")]
    [DataRow("enumeration", "sending")]
    [DataRow("method", "reading")]
    [DataRow("enumeration", "reading")]
    [DataRow("distinct-method", "reading")]
    [DataRow("distinct-enumeration", "reading")]
    public async Task PublicMethodAndEnumerationTokensCancelQueuedSendingAndReadingWork(string kind, string stage)
    {
        using Context context = new();
        using CancellationTokenSource method = new();
        using CancellationTokenSource enumeration = new();
        CancellationToken methodToken = kind == "enumeration" ? default : method.Token;
        CancellationToken enumerationToken = kind == "method" ? default : enumeration.Token;
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? holder = null;
        if (stage == "queued")
        {
            holder = context.Model.RunRequestAsync(async (_, _, token) =>
            {
                started.SetResult();
                await release.Task.WaitAsync(token);
                return 1;
            }, default);
            await started.Task.WaitAsync(Watchdog);
        }
        else if (stage == "sending")
        {
            context.Respond = async token =>
            {
                started.SetResult();
                await release.Task.WaitAsync(token);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = context.Content };
            };
        }

        await using IAsyncEnumerator<ChatResponseUpdate> enumerator = context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")], cancellationToken: methodToken)
            .GetAsyncEnumerator(enumerationToken);
        Task<bool> move = enumerator.MoveNextAsync().AsTask();
        if (stage == "reading")
        {
            await context.Stream.ReadStarted.Task.WaitAsync(Watchdog);
        }
        else if (stage == "sending")
        {
            await started.Task.WaitAsync(Watchdog);
        }
        else
        {
            Assert.AreEqual(0, context.RequestCount);
        }

        Assert.IsFalse(move.IsCompleted);
        CancellationTokenSource caller = kind is "enumeration" or "distinct-enumeration" ? enumeration : method;
        caller.Cancel();

        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => move.WaitAsync(Watchdog));

        Assert.IsTrue(error.CancellationToken.IsCancellationRequested);
        if (!kind.StartsWith("distinct", StringComparison.Ordinal))
        {
            Assert.AreEqual(caller.Token, error.CancellationToken);
        }

        if (stage == "reading")
        {
            Assert.IsTrue(context.Stream.Disposed);
        }

        if (holder is not null)
        {
            Task queued = context.AssertGateAvailableAsync();
            Assert.IsFalse(queued.IsCompleted);
            release.SetResult();
            await holder.WaitAsync(Watchdog);
            await queued.WaitAsync(Watchdog);
        }

        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TerminalFailureInterruptsReadsAndCallerCancellationTakesPrecedence(bool callerCancels)
    {
        using Context context = new();
        using CancellationTokenSource caller = new();
        TaskCompletionSource cleanup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Stream.CancellationCleanup = cleanup.Task;
        await using IAsyncEnumerator<ChatResponseUpdate> enumerator = context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")], cancellationToken: caller.Token).GetAsyncEnumerator();
        Task<bool> move = enumerator.MoveNextAsync().AsTask();
        await context.Stream.ReadStarted.Task.WaitAsync(Watchdog);
        InvalidOperationException terminal = new("model no longer listed");
        context.Model.FailOperations(terminal);
        await context.Stream.CancellationObserved.Task.WaitAsync(Watchdog);
        if (callerCancels)
        {
            caller.Cancel();
        }

        cleanup.SetResult();

        if (callerCancels)
        {
            OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(() => move.WaitAsync(Watchdog));
            Assert.AreEqual(caller.Token, error.CancellationToken);
        }
        else
        {
            Assert.AreSame(terminal, await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => move.WaitAsync(Watchdog)));
        }

        Assert.IsTrue(context.Stream.Disposed);
        Assert.IsTrue(context.Content.Disposed);
        Assert.AreEqual(1, context.RequestCount);
    }

    [TestMethod]
    public async Task ShutdownCancelsActiveReadsAndFutureEnumerationFailsAsDisposed()
    {
        using Context context = new();
        await using IAsyncEnumerator<ChatResponseUpdate> active = context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")]).GetAsyncEnumerator();
        Task<bool> move = active.MoveNextAsync().AsTask();
        await context.Stream.ReadStarted.Task.WaitAsync(Watchdog);
        context.CancelLifetime();

        await Assert.ThrowsAsync<OperationCanceledException>(() => move.WaitAsync(Watchdog));
        Assert.IsTrue(context.Stream.Disposed);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => CollectAsync(context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "next")])).WaitAsync(Watchdog));
        Assert.AreEqual(1, context.RequestCount);
    }

    [TestMethod]
    [DataRow("http")]
    [DataRow("io")]
    public async Task NativeTransportReadFailuresPropagateUnchangedWithoutReplay(string kind)
    {
        using Context context = new();
        Exception original = kind == "http" ? new HttpRequestException("transport failed") : new IOException("transport failed");
        context.Stream.Publish(Chunk("""{"content":"partial"}"""));
        context.Stream.Complete(original);

        try
        {
            await context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")]).ToChatResponseAsync().WaitAsync(Watchdog);
            Assert.Fail("The stream should have failed.");
        }
        catch (Exception error)
        {
            Assert.AreSame(original, error);
        }

        Assert.IsTrue(context.Stream.Disposed);
        Assert.AreEqual(1, context.RequestCount);
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow("image/png", "image_url", ModelModalities.Image, true)]
    [DataRow("image/png", "image_url", ModelModalities.Image, false)]
    [DataRow("audio/wav", "input_audio", ModelModalities.Audio, true)]
    [DataRow("audio/wav", "input_audio", ModelModalities.Audio, false)]
    [DataRow("video/mp4", "input_video", ModelModalities.Video, true)]
    [DataRow("video/mp4", "input_video", ModelModalities.Video, false)]
    public async Task MediaUsesSharedPayloadAndModalitiesCapturedAfterGateAcquisition(string mime, string type, ModelModalities modality, bool supported)
    {
        using Context context = new();
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task holder = context.Model.RunRequestAsync(async (_, _, token) =>
        {
            started.SetResult();
            await release.Task.WaitAsync(token);
            return 1;
        }, default);
        await started.Task.WaitAsync(Watchdog);
        byte[] bytes = [1, 2, 3];
        List<AIContent> contents = [new TextContent("before"), new DataContent(bytes, mime), new UriContent("https://media.invalid/original", mime), new TextContent("after")];
        Task<ChatResponse> queued = context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, contents)])
            .ToChatResponseAsync();
        Assert.IsFalse(queued.IsCompleted);
        Assert.AreEqual(0, context.RequestCount);
        bytes[0] = 9;
        contents.Clear();
        context.Model.InitializeModelProperties(new ModelPropsDto
        {
            Modalities = new ModalitiesDto
            {
                Vision = supported && modality == ModelModalities.Image,
                Audio = supported && modality == ModelModalities.Audio,
                Video = supported && modality == ModelModalities.Video
            }
        });
        context.Stream.Publish(Chunk("""{"content":"answer"}""", "stop"));
        context.Stream.Publish("[DONE]");
        release.SetResult();
        await holder.WaitAsync(Watchdog);

        if (supported)
        {
            Assert.AreEqual("answer", (await queued.WaitAsync(Watchdog)).Text);
            JsonElement media = context.Payload.GetProperty("messages")[0].GetProperty("content");
            Assert.AreEqual("before", media[0].GetProperty("text").GetString());
            Assert.AreEqual(type, media[1].GetProperty("type").GetString());
            string field = modality == ModelModalities.Image ? "url" : "data";
            string value = modality == ModelModalities.Image ? $"data:{mime};base64,AQID" : "AQID";
            Assert.AreEqual(value, media[1].GetProperty(type).GetProperty(field).GetString());
            Assert.AreEqual("https://media.invalid/original", media[2].GetProperty(type).GetProperty("url").GetString());
            Assert.AreEqual("after", media[3].GetProperty("text").GetString());
            Assert.IsTrue(context.Payload.GetProperty("stream").GetBoolean());
            Assert.AreEqual(1, context.RequestCount);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => queued.WaitAsync(Watchdog));
            Assert.AreEqual(0, context.RequestCount);
        }

        await context.AssertGateAvailableAsync();
    }
}