using System.Text.Json;
using System.Text.Json.Nodes;
using LLamaServerClient;
using LLamaServerClient.Chat;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatReasoningTests
{
    [TestMethod]
    public void AssistantHistoryConcatenatesReasoningAndTextAndPreservesToolIdentities()
    {
        using Context context = new();
        Dictionary<string, object?> arguments = new() { ["City"] = "café 🌍" };
        ChatMessage assistant = new(ChatRole.Assistant,
        [
            new TextReasoningContent(" first "), new TextContent("Answer "),
            new FunctionCallContent("call-original/ID", "GetWeather", arguments),
            new TextReasoningContent("second\n"), new TextContent("text"),
            new FunctionCallContent("other-ID", "Parameterless")
        ]) { AuthorName = "assistant author" };

        JsonObject payload = context.Build([assistant]);

        AssertJson("""
                   [{"role":"assistant","name":"assistant author","content":"Answer text","reasoning_content":" first second\n",
                     "tool_calls":[{"id":"call-original/ID","type":"function","function":{"name":"GetWeather","arguments":"{\"City\":\"caf\\u00E9 \\uD83C\\uDF0D\"}"}},
                                   {"id":"other-ID","type":"function","function":{"name":"Parameterless","arguments":"{}"}}]}]
                   """, payload["messages"]!);
        Assert.HasCount(6, assistant.Contents);
        Assert.AreEqual(" first ", ((TextReasoningContent)assistant.Contents[0]).Text);
        Assert.AreEqual("café 🌍", arguments["City"]);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    public void EmptyProtectedDataAndReasoningOnlyHistoryAreSupported(string? protectedData)
    {
        using Context context = new();
        TextReasoningContent reasoning = new(Thoughts) { ProtectedData = protectedData };

        JsonObject payload = context.Build([new ChatMessage(ChatRole.Assistant, [reasoning])]);

        Assert.AreEqual("", payload["messages"]![0]!["content"]!.GetValue<string>());
        Assert.AreEqual(Thoughts, payload["messages"]![0]!["reasoning_content"]!.GetValue<string>());
        Assert.AreEqual(protectedData, reasoning.ProtectedData);
    }

    [TestMethod]
    public void EmptyReasoningIsPreservedAndUnspecifiedReasoningStaysAbsent()
    {
        using Context context = new();
        JsonObject payload = context.Build(
            [new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("")]), new ChatMessage(ChatRole.Assistant, "Answer")]);

        AssertJson("""
                   [{"role":"assistant","content":"","reasoning_content":""},{"role":"assistant","content":"Answer"}]
                   """, payload["messages"]!);
    }

    [TestMethod]
    [DataRow("opaque", "thoughts")]
    [DataRow("opaque", "")]
    [DataRow(" ", "thoughts")]
    public void NonemptyProtectedReasoningFailsExplicitlyBeforeSending(string protectedData, string text)
    {
        using Context context = new();
        TextReasoningContent reasoning = new(text) { ProtectedData = protectedData };
        ChatMessage message = new(ChatRole.Assistant, [reasoning, new TextContent("Answer")]);

        NotSupportedException error = Assert.ThrowsExactly<NotSupportedException>(() => context.Model.GetResponseAsync([message]));

        StringAssert.Contains(error.Message, "Protected reasoning data");
        Assert.AreEqual(protectedData, reasoning.ProtectedData);
        Assert.AreEqual(text, reasoning.Text);
        Assert.HasCount(2, message.Contents);
        Assert.AreEqual(0, context.Payloads.Count);
    }

    [TestMethod]
    [DataRow("user")]
    [DataRow("system")]
    [DataRow("tool")]
    public void ReasoningHistoryRequiresAssistantRole(string role)
    {
        using Context context = new();

        Assert.ThrowsExactly<ArgumentException>(() => context.Build(
            [new ChatMessage(new ChatRole(role), [new TextReasoningContent("thinking")])]));
    }

    [TestMethod]
    [DataRow("thinking")]
    [DataRow("")]
    public void ReasoningCannotBeMixedWithFunctionResults(string reasoning)
    {
        using Context context = new();

        Assert.ThrowsExactly<ArgumentException>(() => context.Build([
            new ChatMessage(ChatRole.Assistant,
                [new TextReasoningContent(reasoning), new FunctionResultContent("call", "result")])
        ]));
    }

    [TestMethod]
    public void ReasoningHistoryIsSnapshottedOnceAndIndependentOfCallerAndPayloadChanges()
    {
        using Context context = new();
        TextReasoningContent firstReasoning = new(" first ");
        TextReasoningContent secondReasoning = new("second\n");
        TextContent answer = new("Answer");
        FunctionCallContent call = new("original-ID", "Parameterless");
        ChatMessage assistant = new(ChatRole.Assistant, [firstReasoning, answer, secondReasoning, call]);
        int enumerations = 0;

        IEnumerable<ChatMessage> Messages()
        {
            Assert.AreEqual(1, ++enumerations);
            yield return assistant;
        }

        ChatCompletionRequestBuilder builder = new(context.Model, Messages(), null, false);
        JsonObject first = builder.Build(ModelModalities.Text);
        string original = first.ToJsonString();
        Assert.AreEqual(" first ", firstReasoning.Text);
        Assert.AreEqual("second\n", secondReasoning.Text);
        Assert.AreEqual("Answer", answer.Text);
        firstReasoning.Text = "changed";
        firstReasoning.ProtectedData = "changed";
        secondReasoning.Text = "changed";
        answer.Text = "changed";
        assistant.Contents.Clear();
        first["messages"]![0]!["reasoning_content"] = "changed";
        first["messages"]![0]!["content"] = "changed";
        first["messages"]![0]!["tool_calls"]![0]!["id"] = "changed";

        AssertJson(original, builder.Build(ModelModalities.Text));
        Assert.AreEqual(1, enumerations);
    }

    [TestMethod]
    public async Task TwoRequestConversationRoundTripsReasoningAnswerAndToolCallWithOriginalId()
    {
        using Context context = new();
        context.Respond = request => request == 1 ? Response("Checking.", Thoughts, ToolCall) : TextResponse;
        ChatOptions options = new() { Reasoning = new ReasoningOptions { Output = ReasoningOutput.Full } };
        List<ChatMessage> history = [new(ChatRole.User, "weather")];

        ChatResponse first = await context.Model.GetResponseAsync(history, options).WaitAsync(Watchdog);
        FunctionCallContent call = first.Messages[0].Contents.OfType<FunctionCallContent>().Single();
        history.AddRange(first.Messages);
        history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "21°C")]));
        ChatResponse second = await context.Model.GetResponseAsync(history, options).WaitAsync(Watchdog);

        Assert.AreEqual("Done", second.Text);
        Assert.HasCount(2, context.Payloads);
        JsonNode assistant = context.Payloads[1]["messages"]![1]!;
        Assert.AreEqual(Thoughts, assistant["reasoning_content"]!.GetValue<string>());
        Assert.AreEqual("Checking.", assistant["content"]!.GetValue<string>());
        Assert.AreEqual("assistant", assistant["role"]!.GetValue<string>());
        Assert.AreEqual("call-original/ID", assistant["tool_calls"]![0]!["id"]!.GetValue<string>());
        Assert.AreEqual("GetWeather", assistant["tool_calls"]![0]!["function"]!["name"]!.GetValue<string>());
        AssertJson("""{"City":"café 🌍"}""", JsonNode.Parse(assistant["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>())!);
        AssertJson("""{"role":"tool","tool_call_id":"call-original/ID","content":"21°C"}""", context.Payloads[1]["messages"]![2]!);
        Assert.HasCount(1, context.Payloads[0]["messages"]!.AsArray());
        Assert.AreEqual(Thoughts, first.Messages[0].Contents.OfType<TextReasoningContent>().Single().Text);
        Assert.AreEqual(Thoughts, ((JsonElement)first.RawRepresentation!).GetProperty("choices")[0]
            .GetProperty("message").GetProperty("reasoning_content").GetString());
    }
}