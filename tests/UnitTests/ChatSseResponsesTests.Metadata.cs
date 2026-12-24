using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatSseResponsesTests
{
    [TestMethod]
    public async Task FinishKeepsConnectionAndGateUntilUsageMetadataAndDoneArrive()
    {
        using Context context = new();
        context.Stream.Publish(Chunk(finish: "stop"));
        await using IAsyncEnumerator<ChatResponseUpdate> enumerator = context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")]).GetAsyncEnumerator();
        Assert.IsTrue(await enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        Assert.AreEqual(ChatFinishReason.Stop, enumerator.Current.FinishReason);
        Assert.HasCount(0, enumerator.Current.Contents);
        Assert.IsFalse(context.Stream.Disposed);
        Task queued = context.AssertGateAvailableAsync();
        Assert.IsFalse(queued.IsCompleted);
        Task<bool> next = enumerator.MoveNextAsync().AsTask();
        Assert.IsFalse(next.IsCompleted);
        context.Stream.Publish(Usage);
        Assert.IsTrue(await next.WaitAsync(Watchdog));
        Assert.IsNull(enumerator.Current.MessageId);
        Assert.IsInstanceOfType<UsageContent>(enumerator.Current.Contents.Single());
        Assert.IsTrue(enumerator.Current.AdditionalProperties!.ContainsKey("timings"));
        Assert.IsFalse(context.Stream.Disposed);
        Assert.IsFalse(queued.IsCompleted);
        context.Stream.Publish("[DONE]");
        Assert.IsFalse(await enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        Assert.IsTrue(context.Stream.Disposed);
        await queued.WaitAsync(Watchdog);
    }

    [TestMethod]
    public async Task UsageDisabledStillRetainsFinishTimingsAndMetadataAfterFinish()
    {
        using Context context = new();
        context.Stream.Publish(Initial);
        context.Stream.Publish(Chunk("""{"content":"answer"}"""));
        JsonObject finish = JsonNode.Parse(Chunk(finish: "length"))!.AsObject();
        finish["timings"] = JsonNode.Parse("""{"predicted_n":99}""");
        context.Stream.Publish(finish.ToJsonString());
        context.Stream.Publish("""
                               {"id":"chat-123","model":"server-model","created":1735689620,"choices":[],
                                "prompt_progress":{"total":10,"processed":10},"future":[1,2],"system_fingerprint":"final"}
                               """);
        context.Stream.Publish("[DONE]");
        JsonObject streamOptions = new() { ["include_usage"] = false, ["other"] = 42 };
        List<ChatResponseUpdate> updates = [];

        ChatResponse response = await RecordAsync(context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")],
                new ChatOptions { AdditionalProperties = new AdditionalPropertiesDictionary { ["stream_options"] = streamOptions } }), updates)
            .ToChatResponseAsync().WaitAsync(Watchdog);

        Assert.IsFalse(context.Payload.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.AreEqual(42, context.Payload.GetProperty("stream_options").GetProperty("other").GetInt32());
        Assert.AreEqual("answer", response.Text);
        Assert.AreEqual(ChatFinishReason.Length, response.FinishReason);
        Assert.IsNull(response.Usage);
        Assert.HasCount(1, response.Messages);
        Assert.HasCount(1, response.Messages[0].Contents);
        Assert.AreEqual(99, ((JsonElement)response.AdditionalProperties!["timings"]!).GetProperty("predicted_n").GetInt32());
        Assert.AreEqual(10, ((JsonElement)response.AdditionalProperties["prompt_progress"]!).GetProperty("total").GetInt32());
        Assert.AreEqual("final", ((JsonElement)response.AdditionalProperties["system_fingerprint"]!).GetString());
        Assert.IsFalse(response.Messages[0].AdditionalProperties!.ContainsKey("timings"));
        Assert.IsTrue(updates.All(update => update.Contents.All(content => content is not UsageContent)));
        Assert.AreEqual(false, streamOptions["include_usage"]!.GetValue<bool>());
    }

    [TestMethod]
    public async Task UsageOnFinishIsEmittedOnceAtResponseScope()
    {
        using Context context = new();
        JsonObject finish = JsonNode.Parse(Chunk("""{"content":"answer"}""", "stop"))!.AsObject();
        finish["usage"] = JsonNode.Parse("""{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12}""");
        context.Stream.Publish(finish.ToJsonString());
        context.Stream.Publish("[DONE]");
        List<ChatResponseUpdate> updates = [];

        ChatResponse response = await RecordAsync(context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")]), updates)
            .ToChatResponseAsync().WaitAsync(Watchdog);

        Assert.HasCount(2, updates);
        Assert.AreEqual(ChatFinishReason.Stop, updates[0].FinishReason);
        Assert.IsTrue(updates[0].Contents.All(content => content is not UsageContent));
        Assert.IsNull(updates[1].MessageId);
        Assert.IsNull(updates[1].FinishReason);
        Assert.IsInstanceOfType<UsageContent>(updates[1].Contents.Single());
        Assert.AreEqual(12L, response.Usage!.TotalTokenCount);
        Assert.AreEqual("answer", response.Text);
        Assert.HasCount(1, response.Messages);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("null")]
    [DataRow("{}")]
    [DataRow("{\"prompt_tokens\":0}")]
    [DataRow("{\"completion_tokens\":2147483648}")]
    [DataRow("{\"total_tokens\":9223372036854775807}")]
    [DataRow("{\"prompt_tokens_details\":null}")]
    [DataRow("{\"prompt_tokens_details\":{}}")]
    [DataRow("{\"prompt_tokens_details\":{\"cached_tokens\":9223372036854775807}}")]
    [DataRow("{\"completion_tokens_details\":{\"reasoning_tokens\":1}}")]
    public async Task OptionalUsageMapsOnlyReportedCountsWithoutInferringFromTimings(string? usage)
    {
        using Context context = new();
        context.Stream.Publish(Chunk(finish: "stop"));
        JsonObject body = JsonNode.Parse(Usage)!.AsObject();
        if (usage is null)
        {
            body.Remove("usage");
        }
        else
        {
            body["usage"] = JsonNode.Parse(usage);
        }

        context.Stream.Publish(body.ToJsonString());
        context.Stream.Publish("[DONE]");

        ChatResponse response = await context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")])
            .ToChatResponseAsync().WaitAsync(Watchdog);

        Assert.HasCount(1, response.Messages);
        Assert.HasCount(0, response.Messages[0].Contents);
        if (usage is null or "null")
        {
            Assert.IsNull(response.Usage);
            return;
        }

        JsonNode expected = JsonNode.Parse(usage)!;
        Assert.IsNotNull(response.Usage);
        Assert.AreEqual(expected["prompt_tokens"]?.GetValue<long>(), response.Usage.InputTokenCount);
        Assert.AreEqual(expected["completion_tokens"]?.GetValue<long>(), response.Usage.OutputTokenCount);
        Assert.AreEqual(expected["total_tokens"]?.GetValue<long>(), response.Usage.TotalTokenCount);
        Assert.AreEqual(expected["prompt_tokens_details"]?["cached_tokens"]?.GetValue<long>(), response.Usage.CachedInputTokenCount);
        Assert.IsNull(response.Usage.ReasoningTokenCount);
    }

    [TestMethod]
    [DataRow(-62135596800L)]
    [DataRow(-1L)]
    [DataRow(0L)]
    [DataRow(1735689600L)]
    [DataRow(253402300799L)]
    public async Task PerChunkTimestampsMayDifferAndAggregateKeepsFirstValidCreationTime(long first)
    {
        using Context context = new();
        context.Stream.Publish(Chunk("""{"role":"assistant"}""", created: first));
        context.Stream.Publish(Chunk("""{"content":"answer"}""", created: 1735689601));
        context.Stream.Publish(Chunk(finish: "stop", created: 1735689602));
        context.Stream.Publish("[DONE]");
        List<ChatResponseUpdate> updates = [];

        ChatResponse response = await RecordAsync(context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")]), updates)
            .ToChatResponseAsync().WaitAsync(Watchdog);

        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(first), updates[0].CreatedAt);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(first > 0 ? first : 1735689601), response.CreatedAt);
        Assert.AreEqual(response.CreatedAt, response.Messages[0].CreatedAt);
        Assert.HasCount(1, response.Messages);
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{\"role\":null,\"content\":null,\"reasoning_content\":null,\"name\":null,\"tool_calls\":null}")]
    [DataRow("{\"content\":\"\",\"reasoning_content\":\"\",\"tool_calls\":[]}")]
    public async Task EmptyNullAndMissingDeltaFieldsAreAccepted(string delta)
    {
        using Context context = new();
        context.Stream.Publish(Chunk(delta));
        context.Stream.Publish(Chunk(finish: "stop"));
        context.Stream.Publish("[DONE]");

        ChatResponse response = await context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")])
            .ToChatResponseAsync().WaitAsync(Watchdog);

        Assert.AreEqual("", response.Text);
        Assert.HasCount(1, response.Messages);
        Assert.IsTrue(response.Messages[0].Contents.All(content => content is TextContent));
        Assert.AreEqual(ChatFinishReason.Stop, response.FinishReason);
    }
}