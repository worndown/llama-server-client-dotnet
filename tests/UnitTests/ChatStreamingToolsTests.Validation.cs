using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatStreamingToolsTests
{
    [TestMethod]
    [DataRow("")]
    [DataRow("{")]
    [DataRow("{\"value\":\"unfinished")]
    [DataRow("{\"value\":}")]
    [DataRow("{\"value\":1} trailing")]
    [DataRow("[]")]
    [DataRow("null")]
    [DataRow("1")]
    [DataRow("true")]
    [DataRow("\"text\"")]
    public async Task InvalidArgumentsRetainOriginalTextAndExceptionForBothToolAndLengthFinish(string arguments)
    {
        using Context context = new();
        ControlledEventStream second = context.AddStream();
        foreach ((ControlledEventStream, string) item in new[] { (context.Stream, "tool_calls"), (second, "length") })
        {
            item.Item1.Publish(Chunk(ToolDelta(Tool(arguments[..(arguments.Length / 2)], id: "invalid-id", name: "Invalid", type: true))));
            item.Item1.Publish(Chunk(ToolDelta(Tool(arguments[(arguments.Length / 2)..]))));
            item.Item1.Publish(Chunk(finish: item.Item2));
            item.Item1.Publish(Usage);
            item.Item1.Publish("[DONE]");
        }

        foreach (string finish in new[] { "tool_calls", "length" })
        {
            ChatResponse response = await context.Responses().ToChatResponseAsync().WaitAsync(Watchdog);
            Assert.HasCount(1, response.Messages);
            Assert.AreEqual(finish, response.FinishReason?.Value);
            FunctionCallContent call = (FunctionCallContent)response.Messages[0].Contents.Single();
            Assert.AreEqual("invalid-id", call.CallId);
            Assert.AreEqual("Invalid", call.Name);
            Assert.IsNull(call.Arguments);
            Assert.IsInstanceOfType<JsonException>(call.Exception);
            Assert.AreEqual(arguments, ((JsonElement)call.RawRepresentation!).GetProperty("function").GetProperty("arguments").GetString());
            Assert.AreEqual(12L, response.Usage!.TotalTokenCount);
        }

        await context.AssertGateAvailableAsync();
        Assert.IsTrue(context.Streams.All(stream => stream.Disposed));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AbsentArgumentsAreNotInventedAndEmptyObjectArgumentsAreParameterless(bool absent)
    {
        using Context context = new();
        context.Stream.Publish(Chunk(ToolDelta(Tool(absent ? null : "{}", id: "parameterless", name: "Parameterless")), "tool_calls"));
        context.Stream.Publish("[DONE]");

        ChatResponse response = await context.Responses().ToChatResponseAsync().WaitAsync(Watchdog);

        FunctionCallContent call = (FunctionCallContent)response.Messages.Single().Contents.Single();
        Assert.AreEqual(ChatRole.Assistant, response.Messages[0].Role);
        if (absent)
        {
            Assert.IsNull(call.Arguments);
            Assert.IsInstanceOfType<JsonException>(call.Exception);
        }
        else
        {
            Assert.IsNull(call.Exception);
            Assert.HasCount(0, call.Arguments!);
        }
    }

    [TestMethod]
    [DataRow("id", null)]
    [DataRow("id", "")]
    [DataRow("id", " \t")]
    [DataRow("name", null)]
    [DataRow("name", "")]
    [DataRow("name", " \t")]
    public async Task MissingCompleteIdentityFailsAtFinishWithoutEmittingAnyCalls(string field, string? value)
    {
        using Context context = new();
        context.Stream.Publish(Chunk(ToolDelta(Tool("{}", 0, "valid-id", "Valid", true),
            Tool("{}", 1, field == "id" ? value : "invalid-id", field == "name" ? value : "Invalid", true))));
        context.Stream.Publish(Chunk(finish: "length"));
        List<ChatResponseUpdate> updates = [];

        await Assert.ThrowsExactlyAsync<JsonException>(() => CollectAsync(RecordAsync(context.Responses(), updates)).WaitAsync(Watchdog));

        Assert.HasCount(1, updates);
        Assert.HasCount(0, updates[0].Contents);
        Assert.IsNull(updates[0].FinishReason);
        Assert.IsTrue(context.Stream.Disposed);
        Assert.IsTrue(context.Contents[0].Disposed);
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow("index", null)]
    [DataRow("index", "null")]
    [DataRow("index", "-1")]
    [DataRow("index", "0.0")]
    [DataRow("index", "1.5")]
    [DataRow("index", "2147483648")]
    [DataRow("index", "\"0\"")]
    [DataRow("index", "true")]
    [DataRow("index", "{}")]
    [DataRow("id", "null")]
    [DataRow("id", "1")]
    [DataRow("id", "[]")]
    [DataRow("type", "null")]
    [DataRow("type", "1")]
    [DataRow("type", "{}")]
    [DataRow("type", "\"\"")]
    [DataRow("type", "\"hosted\"")]
    [DataRow("type", "\"Function\"")]
    [DataRow("function", "null")]
    [DataRow("function", "[]")]
    [DataRow("function", "\"function\"")]
    [DataRow("function.name", "null")]
    [DataRow("function.name", "1")]
    [DataRow("function.name", "true")]
    [DataRow("function.arguments", "null")]
    [DataRow("function.arguments", "{}")]
    [DataRow("function.arguments", "[]")]
    [DataRow("function.arguments", "1")]
    [DataRow("function.arguments", "true")]
    public async Task InvalidToolFieldsThrowProtocolExceptionsAndReleaseResources(string field, string? value)
    {
        using Context context = new();
        JsonObject tool = Tool("{}", id: "original-id", name: "Original", type: true);
        string[] parts = field.Split('.');
        JsonObject parent = parts.Length == 1 ? tool : tool[parts[0]]!.AsObject();
        if (value is null)
        {
            parent.Remove(parts[^1]);
        }
        else
        {
            parent[parts[^1]] = JsonNode.Parse(value);
        }

        context.Stream.Publish(Chunk(ToolDelta(tool)));

        await Assert.ThrowsExactlyAsync<JsonException>(() => CollectAsync(context.Responses()).WaitAsync(Watchdog));

        Assert.AreEqual(1, context.RequestCount);
        Assert.IsTrue(context.Stream.Disposed);
        Assert.IsTrue(context.Contents[0].Disposed);
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("1")]
    [DataRow("\"tools\"")]
    [DataRow("[null]")]
    [DataRow("[1]")]
    [DataRow("[[]]")]
    public async Task InvalidToolArraysAndEntriesThrowJsonException(string tools)
    {
        using Context context = new();
        context.Stream.Publish(Chunk($$"""{"tool_calls":{{tools}}}"""));

        await Assert.ThrowsExactlyAsync<JsonException>(() => CollectAsync(context.Responses()).WaitAsync(Watchdog));

        Assert.IsTrue(context.Stream.Disposed);
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow("id", "changed-id")]
    [DataRow("name", "Changed")]
    [DataRow("type", "hosted")]
    public async Task ConflictingRepeatedIdentityOrUnsupportedTypeFailsBeforeFinish(string field, string value)
    {
        using Context context = new();
        context.Stream.Publish(Chunk(ToolDelta(Tool("{", id: "original-id", name: "Original", type: true))));
        JsonObject continuation = Tool("}");
        if (field == "name")
        {
            continuation["function"]!["name"] = value;
        }
        else
        {
            continuation[field] = value;
        }

        context.Stream.Publish(Chunk(ToolDelta(continuation)));
        List<ChatResponseUpdate> updates = [];

        await Assert.ThrowsExactlyAsync<JsonException>(() => CollectAsync(RecordAsync(context.Responses(), updates)).WaitAsync(Watchdog));

        Assert.HasCount(1, updates);
        Assert.HasCount(0, updates[0].Contents);
        Assert.IsTrue(context.Stream.Disposed);
        await context.AssertGateAvailableAsync();
    }
}