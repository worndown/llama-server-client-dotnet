using System.Text.Json;
using LLamaServerClient;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatStreamingToolsTests
{
    [TestMethod]
    public async Task CompleteRepeatedEnumerationsOwnIndependentToolBuffers()
    {
        using Context context = new();
        ControlledEventStream second = context.AddStream();
        context.Stream.Publish(Chunk(ToolDelta(Tool("{\"first\":1}", id: "first-id", name: "First", type: true)), "tool_calls"));
        context.Stream.Publish(Usage);
        context.Stream.Publish("[DONE]");
        second.Publish(Chunk(ToolDelta(Tool("{\"second\":2}", id: "second-id", name: "Second", type: true)), "tool_calls"));
        second.Publish("[DONE]");
        IAsyncEnumerable<ChatResponseUpdate> source = context.Responses();

        ChatResponse firstResponse = await source.ToChatResponseAsync().WaitAsync(Watchdog);
        ChatResponse secondResponse = await source.ToChatResponseAsync().WaitAsync(Watchdog);

        FunctionCallContent firstCall = (FunctionCallContent)firstResponse.Messages.Single().Contents.Single();
        FunctionCallContent secondCall = (FunctionCallContent)secondResponse.Messages.Single().Contents.Single();
        Assert.AreEqual("first-id", firstCall.CallId);
        Assert.AreEqual("second-id", secondCall.CallId);
        Assert.AreEqual("Second", secondCall.Name);
        Assert.HasCount(1, secondCall.Arguments!);
        Assert.AreEqual(2, ((JsonElement)secondCall.Arguments!["second"]!).GetInt32());
        Assert.IsNull(firstCall.Exception);
        Assert.IsNull(secondCall.Exception);
        Assert.IsTrue(context.Streams.All(stream => stream.Disposed));
        Assert.IsTrue(context.Contents.All(content => content.Disposed));
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow("dispose")]
    [DataRow("method-cancel")]
    [DataRow("enumeration-cancel")]
    public async Task AbandonedPartialBuffersReleaseResourcesAndDoNotLeakIntoTheNextEnumeration(string mode)
    {
        using Context context = new();
        using CancellationTokenSource cancellation = new();
        ControlledEventStream second = context.AddStream();
        context.Stream.Publish(Chunk(ToolDelta(Tool("{\"abandoned\":", id: "abandoned-id", name: "Abandoned", type: true))));
        second.Publish(Chunk(ToolDelta(Tool("{\"next\":2}", id: "next-id", name: "Next", type: true)), "tool_calls"));
        second.Publish("[DONE]");
        IAsyncEnumerable<ChatResponseUpdate> source = context.Responses(mode == "method-cancel" ? cancellation.Token : default);
        await using IAsyncEnumerator<ChatResponseUpdate> enumerator = source.GetAsyncEnumerator(mode == "enumeration-cancel" ? cancellation.Token : default);
        Assert.IsTrue(await enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        ChatResponseUpdate partial = enumerator.Current;
        Assert.HasCount(0, partial.Contents);
        Task queued = context.AssertGateAvailableAsync();
        Assert.IsFalse(queued.IsCompleted);
        if (mode != "dispose")
        {
            Task<bool> next = enumerator.MoveNextAsync().AsTask();
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => next.WaitAsync(Watchdog));
        }

        await enumerator.DisposeAsync().AsTask().WaitAsync(Watchdog);
        await queued;
        Assert.IsTrue(context.Stream.Disposed);
        Assert.IsTrue(context.Contents[0].Disposed);
        ChatResponse response = await (mode == "method-cancel" ? context.Responses() : source).ToChatResponseAsync().WaitAsync(Watchdog);

        FunctionCallContent call = (FunctionCallContent)response.Messages.Single().Contents.Single();
        Assert.AreEqual("next-id", call.CallId);
        Assert.AreEqual("Next", call.Name);
        Assert.IsNull(call.Exception);
        Assert.HasCount(1, call.Arguments!);
        Assert.AreEqual(2, ((JsonElement)call.Arguments!["next"]!).GetInt32());
        Assert.AreEqual("{\"abandoned\":", ((JsonElement)partial.RawRepresentation!).GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0].GetProperty("function").GetProperty("arguments").GetString());
        Assert.IsTrue(second.Disposed);
        Assert.AreEqual(2, context.RequestCount);
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    public async Task ConcurrentEnumerationsOfOneSourceSerializeRequestsWithoutSharingBuffers()
    {
        using Context context = new();
        ControlledEventStream second = context.AddStream();
        context.Stream.Publish(Chunk(ToolDelta(Tool("{\"first\":", id: "first-id", name: "First", type: true))));
        second.Publish(Chunk(ToolDelta(Tool("{\"second\":2}", id: "second-id", name: "Second", type: true)), "tool_calls"));
        second.Publish("[DONE]");
        IAsyncEnumerable<ChatResponseUpdate> source = context.Responses();
        await using IAsyncEnumerator<ChatResponseUpdate> first = source.GetAsyncEnumerator();
        Assert.IsTrue(await first.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        Task<ChatResponse> queued = source.ToChatResponseAsync();
        Assert.IsFalse(queued.IsCompleted);
        Assert.AreEqual(1, context.RequestCount);
        context.Stream.Publish(Chunk(ToolDelta(Tool("1}")), "tool_calls"));
        Assert.IsTrue(await first.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        FunctionCallContent firstCall = (FunctionCallContent)first.Current.Contents.Single();
        Assert.AreEqual("first-id", firstCall.CallId);
        Assert.IsNull(firstCall.Exception);
        Assert.IsFalse(context.Stream.Disposed);
        Assert.IsFalse(queued.IsCompleted);
        context.Stream.Publish(Usage);
        context.Stream.Publish("[DONE]");
        while (await first.MoveNextAsync().AsTask().WaitAsync(Watchdog))
        {
            Assert.IsTrue(first.Current.Contents.All(content => content is not FunctionCallContent));
        }

        ChatResponse response = await queued.WaitAsync(Watchdog);

        FunctionCallContent secondCall = (FunctionCallContent)response.Messages.Single().Contents.Single();
        Assert.AreEqual("second-id", secondCall.CallId);
        Assert.IsNull(secondCall.Exception);
        Assert.HasCount(1, secondCall.Arguments!);
        Assert.AreEqual(2, ((JsonElement)secondCall.Arguments!["second"]!).GetInt32());
        Assert.AreEqual(2, context.RequestCount);
        Assert.IsTrue(context.Streams.All(stream => stream.Disposed));
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    public async Task ConcurrentModelsHoldIndependentInterleavedPartialBuffers()
    {
        using Context firstContext = new();
        using Context secondContext = new();
        firstContext.Stream.Publish(Chunk(ToolDelta(Tool("{\"first\":", id: "first-id", name: "First", type: true))));
        secondContext.Stream.Publish(Chunk(ToolDelta(Tool("{\"second\":", id: "second-id", name: "Second", type: true))));
        await using IAsyncEnumerator<ChatResponseUpdate> first = firstContext.Responses().GetAsyncEnumerator();
        await using IAsyncEnumerator<ChatResponseUpdate> second = secondContext.Responses().GetAsyncEnumerator();
        Assert.IsTrue((await Task.WhenAll(first.MoveNextAsync().AsTask(), second.MoveNextAsync().AsTask()).WaitAsync(Watchdog)).All(value => value));
        secondContext.Stream.Publish(Chunk(ToolDelta(Tool("2}")), "tool_calls"));
        Assert.IsTrue(await second.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        firstContext.Stream.Publish(Chunk(ToolDelta(Tool("1}")), "tool_calls"));
        Assert.IsTrue(await first.MoveNextAsync().AsTask().WaitAsync(Watchdog));

        FunctionCallContent firstCall = (FunctionCallContent)first.Current.Contents.Single();
        FunctionCallContent secondCall = (FunctionCallContent)second.Current.Contents.Single();
        Assert.AreEqual("first-id", firstCall.CallId);
        Assert.AreEqual("second-id", secondCall.CallId);
        Assert.AreEqual(1, ((JsonElement)firstCall.Arguments!["first"]!).GetInt32());
        Assert.AreEqual(2, ((JsonElement)secondCall.Arguments!["second"]!).GetInt32());
        Assert.IsNull(firstCall.Exception);
        Assert.IsNull(secondCall.Exception);
        firstContext.Stream.Publish("[DONE]");
        secondContext.Stream.Publish("[DONE]");
        Assert.IsTrue((await Task.WhenAll(first.MoveNextAsync().AsTask(), second.MoveNextAsync().AsTask()).WaitAsync(Watchdog)).All(value => !value));
        Assert.IsTrue(firstContext.Stream.Disposed);
        Assert.IsTrue(secondContext.Stream.Disposed);
        await Task.WhenAll(firstContext.AssertGateAvailableAsync(), secondContext.AssertGateAvailableAsync());
    }
}
