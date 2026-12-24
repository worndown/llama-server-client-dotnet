using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatSseResponsesTests
{
    [TestMethod]
    [DataRow("{")]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("1")]
    [DataRow("true")]
    [DataRow("\"chunk\"")]
    [DataRow("{}")]
    public async Task MalformedJsonAndEnvelopesThrowJsonExceptionAndDisposeConnection(string body)
    {
        using Context context = new();
        context.Stream.Publish(body);

        await Assert.ThrowsAsync<JsonException>(() => CollectAsync(context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")])).WaitAsync(Watchdog));

        Assert.IsTrue(context.Stream.Disposed);
        Assert.AreEqual(1, context.RequestCount);
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow("id", null)]
    [DataRow("id", "null")]
    [DataRow("id", "\"\"")]
    [DataRow("id", "\" \"")]
    [DataRow("id", "123")]
    [DataRow("model", null)]
    [DataRow("model", "null")]
    [DataRow("model", "\"\"")]
    [DataRow("model", "false")]
    [DataRow("created", null)]
    [DataRow("created", "null")]
    [DataRow("created", "\"1735689600\"")]
    [DataRow("created", "1.5")]
    [DataRow("created", "false")]
    [DataRow("created", "-62135596801")]
    [DataRow("created", "253402300800")]
    [DataRow("created", "9223372036854775808")]
    [DataRow("object", "1")]
    [DataRow("system_fingerprint", "{}")]
    [DataRow("timings", "[]")]
    [DataRow("prompt_progress", "true")]
    [DataRow("choices", null)]
    [DataRow("choices", "null")]
    [DataRow("choices", "{}")]
    [DataRow("choices", "[null]")]
    [DataRow("choices", "[1]")]
    [DataRow("choices", "[{}]")]
    [DataRow("choices", "[{\"index\":0},{\"index\":0}]")]
    [DataRow("choices.0.index", null)]
    [DataRow("choices.0.index", "null")]
    [DataRow("choices.0.index", "\"0\"")]
    [DataRow("choices.0.index", "0.0")]
    [DataRow("choices.0.index", "0.5")]
    [DataRow("choices.0.index", "false")]
    [DataRow("choices.0.index", "-1")]
    [DataRow("choices.0.index", "1")]
    [DataRow("choices.0.index", "2147483648")]
    [DataRow("choices.0.finish_reason", "\"\"")]
    [DataRow("choices.0.finish_reason", "\" \"")]
    [DataRow("choices.0.finish_reason", "0")]
    [DataRow("choices.0.delta", null)]
    [DataRow("choices.0.delta", "null")]
    [DataRow("choices.0.delta", "[]")]
    [DataRow("choices.0.delta", "\"text\"")]
    [DataRow("choices.0.delta.role", "\"\"")]
    [DataRow("choices.0.delta.role", "\" \"")]
    [DataRow("choices.0.delta.role", "1")]
    [DataRow("choices.0.delta.content", "1")]
    [DataRow("choices.0.delta.content", "true")]
    [DataRow("choices.0.delta.content", "{}")]
    [DataRow("choices.0.delta.content", "[]")]
    [DataRow("choices.0.delta.name", "1")]
    [DataRow("choices.0.delta.created", "null")]
    [DataRow("choices.0.delta.created", "1.5")]
    [DataRow("choices.0.delta.created", "253402300800")]
    [DataRow("choices.0.delta.reasoning_content", "1")]
    [DataRow("choices.0.delta.reasoning_content", "[]")]
    [DataRow("choices.0.delta.tool_calls", "{}")]
    [DataRow("choices.0.logprobs", "[]")]
    [DataRow("usage", "[]")]
    [DataRow("usage", "1")]
    [DataRow("usage", "{\"prompt_tokens\":null}")]
    [DataRow("usage", "{\"prompt_tokens\":-1}")]
    [DataRow("usage", "{\"prompt_tokens\":1.5}")]
    [DataRow("usage", "{\"prompt_tokens\":\"1\"}")]
    [DataRow("usage", "{\"prompt_tokens\":9223372036854775808}")]
    [DataRow("usage", "{\"completion_tokens\":null}")]
    [DataRow("usage", "{\"completion_tokens\":-1}")]
    [DataRow("usage", "{\"completion_tokens\":false}")]
    [DataRow("usage", "{\"completion_tokens\":1e100}")]
    [DataRow("usage", "{\"total_tokens\":null}")]
    [DataRow("usage", "{\"total_tokens\":-1}")]
    [DataRow("usage", "{\"total_tokens\":1.5}")]
    [DataRow("usage", "{\"total_tokens\":{}}")]
    [DataRow("usage", "{\"prompt_tokens_details\":[]}")]
    [DataRow("usage", "{\"prompt_tokens_details\":{\"cached_tokens\":null}}")]
    [DataRow("usage", "{\"prompt_tokens_details\":{\"cached_tokens\":-1}}")]
    [DataRow("usage", "{\"prompt_tokens_details\":{\"cached_tokens\":1.5}}")]
    [DataRow("usage", "{\"prompt_tokens_details\":{\"cached_tokens\":\"1\"}}")]
    [DataRow("usage", "{\"prompt_tokens_details\":{\"cached_tokens\":9223372036854775808}}")]
    public async Task MalformedKnownFieldsThrowJsonExceptionAndReleaseGate(string field, string? value)
    {
        using Context context = new();
        context.Stream.Publish(ChangeChunk(field, value));

        await Assert.ThrowsExactlyAsync<JsonException>(() => CollectAsync(context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")])).WaitAsync(Watchdog));

        Assert.IsTrue(context.Stream.Disposed);
        Assert.IsTrue(context.Content.Disposed);
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow("id", false)]
    [DataRow("model", false)]
    [DataRow("id", true)]
    [DataRow("model", true)]
    public async Task ChangedIdentityFailsOnContentAndUsageOnlyChunks(string field, bool usageOnly)
    {
        using Context context = new();
        context.Stream.Publish(Initial);
        if (usageOnly)
        {
            context.Stream.Publish(Chunk(finish: "stop"));
        }

        JsonObject chunk = JsonNode.Parse(usageOnly ? Usage : Chunk("""{"content":"answer"}"""))!.AsObject();
        chunk[field] = "changed";
        context.Stream.Publish(chunk.ToJsonString());

        await Assert.ThrowsExactlyAsync<JsonException>(() => CollectAsync(context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")])).WaitAsync(Watchdog));

        Assert.IsTrue(context.Stream.Disposed);
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DoneWithoutFinishThrowsJsonExceptionInsteadOfReturningPartialSuccess(bool withChunks)
    {
        using Context context = new();
        if (withChunks)
        {
            context.Stream.Publish(Initial);
            context.Stream.Publish(Chunk("""{"content":"partial answer"}"""));
            context.Stream.Publish(Usage);
        }

        context.Stream.Publish("[DONE]");

        await Assert.ThrowsExactlyAsync<JsonException>(() => context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")])
            .ToChatResponseAsync().WaitAsync(Watchdog));

        Assert.IsTrue(context.Stream.Disposed);
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow("empty")]
    [DataRow("text")]
    [DataRow("finish")]
    [DataRow("usage")]
    public async Task EofBeforeDoneThrowsIOExceptionEvenAfterFinishOrUsage(string stage)
    {
        using Context context = new();
        if (stage != "empty")
        {
            context.Stream.Publish(Chunk("""{"content":"partial answer"}"""));
        }

        if (stage is "finish" or "usage")
        {
            context.Stream.Publish(Chunk(finish: "stop"));
        }

        if (stage == "usage")
        {
            context.Stream.Publish(Usage);
        }

        context.Stream.Complete();

        IOException error = await Assert.ThrowsExactlyAsync<IOException>(() => context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")])
            .ToChatResponseAsync().WaitAsync(Watchdog));

        StringAssert.Contains(error.Message, "[DONE]");
        Assert.IsTrue(context.Stream.Disposed);
        Assert.AreEqual(1, context.RequestCount);
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("stop")]
    public async Task AnotherChoiceAfterFinishThrowsJsonException(string? secondFinish)
    {
        using Context context = new();
        context.Stream.Publish(Chunk(finish: "stop"));
        context.Stream.Publish(Chunk("""{"content":"late answer"}""", secondFinish));
        context.Stream.Publish("[DONE]");

        await Assert.ThrowsExactlyAsync<JsonException>(() => CollectAsync(context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")])).WaitAsync(Watchdog));

        Assert.IsTrue(context.Stream.Disposed);
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow(HttpStatusCode.BadRequest, "{\"error\":{\"code\":123,\"message\":\"server detail\"}}")]
    [DataRow(HttpStatusCode.Unauthorized, "{\"error\":{\"message\":\"server detail\"}}")]
    [DataRow(HttpStatusCode.ServiceUnavailable, "{\"error\":{\"code\":123,\"message\":\"server detail\"}}")]
    [DataRow(HttpStatusCode.InternalServerError, "{")]
    [DataRow(HttpStatusCode.ServiceUnavailable, "")]
    public async Task HttpEstablishmentErrorsPreserveActualStatusAndDetails(HttpStatusCode status, string body)
    {
        using Context context = new();
        context.Respond = _ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });

        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")])
            .ToChatResponseAsync().WaitAsync(Watchdog));

        Assert.AreEqual(status, error.StatusCode);
        if (body.Contains("server detail"))
        {
            StringAssert.Contains(error.Message, "server detail");
        }

        if (body.Contains("123"))
        {
            StringAssert.Contains(error.Message, "123");
        }

        Assert.AreEqual(1, context.RequestCount);
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow("embedded", "initial")]
    [DataRow("embedded", "text")]
    [DataRow("embedded", "finish")]
    [DataRow("embedded", "usage")]
    [DataRow("named", "initial")]
    [DataRow("named", "text")]
    [DataRow("direct", "initial")]
    [DataRow("string-code", "initial")]
    public async Task InBandErrorsAreParsedBeforeChunkValidationAndNeverFabricatePartialSuccess(string kind, string stage)
    {
        using Context context = new();
        if (stage != "initial")
        {
            context.Stream.Publish(Chunk("""{"content":"partial answer"}"""));
        }

        if (stage is "finish" or "usage")
        {
            context.Stream.Publish(Chunk(finish: "stop"));
        }

        if (stage == "usage")
        {
            context.Stream.Publish(Usage);
        }

        string details = kind == "string-code"
            ? """{"code":"server_code","message":"server detail","type":"server_error"}"""
            : """{"code":500,"message":"server detail","type":"server_error"}""";
        string body = kind == "direct" ? details : $$"""{"error":{{details}}}""";
        if (kind is "named" or "direct")
        {
            context.Stream.PublishRaw($"event: error\ndata: {body}\n\n");
        }
        else
        {
            context.Stream.Publish(body);
        }

        context.Stream.Publish("[DONE]");

        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")])
            .ToChatResponseAsync().WaitAsync(Watchdog));

        Assert.IsNull(error.StatusCode);
        StringAssert.Contains(error.Message, kind == "string-code" ? "server_code" : "500");
        StringAssert.Contains(error.Message, "server detail");
        StringAssert.Contains(error.Message, "server_error");
        Assert.IsTrue(context.Stream.Disposed);
        await context.AssertGateAvailableAsync();
        context.Dispose();
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(body), (JsonElement)error.Data["RawRepresentation"]!));
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("{\"code\":true}")]
    [DataRow("{\"message\":123}")]
    [DataRow("{\"type\":[]}")]
    public async Task MalformedErrorEventsFailWithJsonException(string details)
    {
        using Context context = new();
        context.Stream.PublishRaw($"event: error\ndata: {details}\n\n");

        await Assert.ThrowsExactlyAsync<JsonException>(() => CollectAsync(context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")])).WaitAsync(Watchdog));

        Assert.IsTrue(context.Stream.Disposed);
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow("function_call", "{\"name\":\"Tool\",\"arguments\":\"{}\"}")]
    [DataRow("audio", "{\"data\":\"AQ==\"}")]
    [DataRow("images", "[{\"url\":\"image.png\"}]")]
    [DataRow("video", "{\"url\":\"video.mp4\"}")]
    public async Task UnsupportedSemanticDeltasFailExplicitlyAndRetainOwnedChunkJson(string field, string value)
    {
        using Context context = new();
        string body = ChangeChunk($"choices.0.delta.{field}", value);
        context.Stream.Publish(body);

        NotSupportedException error = await Assert.ThrowsExactlyAsync<NotSupportedException>(() => CollectAsync(context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")])).WaitAsync(Watchdog));

        Assert.IsTrue(context.Stream.Disposed);
        await context.AssertGateAvailableAsync();
        context.Dispose();
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(body), (JsonElement)error.Data["RawRepresentation"]!));
    }

    private static string ChangeChunk(string path, string? value)
    {
        JsonNode root = JsonNode.Parse(Initial)!;
        string[] parts = path.Split('.');
        JsonNode parent = root;
        foreach (string part in parts[..^1])
        {
            parent = (parent is JsonArray array ? array[int.Parse(part)] : parent[part])!;
        }

        if (value is null)
        {
            parent.AsObject().Remove(parts[^1]);
        }
        else
        {
            parent[parts[^1]] = JsonNode.Parse(value);
        }

        return root.ToJsonString();
    }
}