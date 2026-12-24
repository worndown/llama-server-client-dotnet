using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatToolsAndJsonTests
{
    [TestMethod]
    [DataRow(false, false, "formatted")]
    [DataRow(true, false, "formatted")]
    [DataRow(false, true, "formatted")]
    [DataRow(true, true, "formatted")]
    [DataRow(false, false, "incorrect")]
    [DataRow(true, false, "incorrect")]
    [DataRow(false, true, "incorrect")]
    [DataRow(true, true, "incorrect")]
    [DataRow(false, false, "unrelated")]
    [DataRow(true, false, "unrelated")]
    [DataRow(false, true, "unrelated")]
    [DataRow(true, true, "unrelated")]
    public async Task DistinctParallelCallsPreserveResultsAndArbitraryFinalText(bool streaming, bool middleware, string answer)
    {
        const string clockCall = """
                                 {"id":"clock/Original","type":"function","function":{"name":"get_datetime","arguments":"{}"}}
                                 """;
        const string locationCall = """
                                    {"id":"location/Original","type":"function","function":{"name":"get_location","arguments":"{}"}}
                                    """;
        string finalText = answer switch
        {
            "formatted" => "Here are the results:\n\n- **Date:** December 22, 2026 (10:30:00 AM, America/Los_Angeles)\n- **City:** Portland, Oregon, United States",
            "incorrect" => "The date is January 1, 1900 and the city is Paris.",
            _ => "I cannot determine the date or city."
        };
        object clock = new { date = "2026-12-22", time = "10:30:00", timezone = "America/Los_Angeles" };
        object location = new { city = "Portland", region = "Oregon", country = "United States" };
        int clockInvocations = 0;
        int locationInvocations = 0;
        AIFunction clockTool = AIFunctionFactory.Create(() =>
        {
            Interlocked.Increment(ref clockInvocations);
            return clock;
        }, "get_datetime");
        AIFunction locationTool = AIFunctionFactory.Create(() =>
        {
            Interlocked.Increment(ref locationInvocations);
            return location;
        }, "get_location");
        using Context context = new();
        JsonObject finalEnvelope = JsonNode.Parse(TextResponse)!.AsObject();
        finalEnvelope["choices"]![0]!["message"]!["content"] = finalText;
        string[] responses = [Response(null, clockCall, locationCall), finalEnvelope.ToJsonString()];
        context.Respond = request =>
        {
            Assert.IsTrue(request <= responses.Length, "Only two SDK requests are expected.");
            return streaming ? AsEventStream(responses[request - 1]) : responses[request - 1];
        };
        ChatOptions options = new() { Tools = [clockTool, locationTool], ToolMode = ChatToolMode.Auto, AllowMultipleToolCalls = true };
        List<ChatMessage> history = [new(ChatRole.User, "Report the date and city.")];

        Task<ChatResponse> InferAsync(IChatClient client) => (streaming
            ? client.GetStreamingResponseAsync(history, options).ToChatResponseAsync()
            : client.GetResponseAsync(history, options)).WaitAsync(Watchdog);

        ChatResponse final;
        if (middleware)
        {
            using IChatClient pipeline = new ChatClientBuilder(context.Model).UseFunctionInvocation(configure: client =>
            {
                client.MaximumIterationsPerRequest = 2;
                client.AllowConcurrentInvocation = true;
            }).Build();
            final = await InferAsync(pipeline);
            Assert.HasCount(1, history);
            Assert.AreEqual(1, clockInvocations);
            Assert.AreEqual(1, locationInvocations);
        }
        else
        {
            ChatResponse first = await InferAsync(context.Model);
            Assert.AreEqual(ChatFinishReason.ToolCalls, first.FinishReason);
            FunctionCallContent[] calls = first.Messages[0].Contents.OfType<FunctionCallContent>().ToArray();
            Assert.HasCount(2, calls);
            CollectionAssert.AreEqual(new[] { "clock/Original", "location/Original" }, calls.Select(c => c.CallId).ToArray());
            CollectionAssert.AreEqual(new[] { "get_datetime", "get_location" }, calls.Select(c => c.Name).ToArray());
            foreach (FunctionCallContent call in calls)
            {
                Assert.IsNull(call.Exception);
                Assert.HasCount(0, call.Arguments!);
            }

            history.AddRange(first.Messages);

            // Results intentionally arrive in the reverse order; IDs must retain their association.
            history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(calls[1].CallId, location), new FunctionResultContent(calls[0].CallId, clock)]));
            options.ToolMode = ChatToolMode.None;
            final = await InferAsync(context.Model);
            Assert.AreEqual(0, clockInvocations);
            Assert.AreEqual(0, locationInvocations);
        }

        // The SDK must preserve any server answer, including rephrased, wrong, or unrelated answers.
        Assert.AreEqual(finalText, final.Text);
        Assert.AreEqual(ChatFinishReason.Stop, final.FinishReason);
        Assert.HasCount(2, context.Payloads);
        foreach (JsonObject payload in context.Payloads)
        {
            Assert.AreEqual(streaming, payload["stream"]!.GetValue<bool>());
            Assert.IsTrue(payload["parallel_tool_calls"]!.GetValue<bool>());
        }

        JsonArray sent = context.Payloads[1]["messages"]!.AsArray();
        Assert.HasCount(4, sent);
        Assert.AreEqual("Report the date and city.", sent[0]!["content"]!.GetValue<string>());
        JsonArray wireCalls = sent[1]!["tool_calls"]!.AsArray();
        Assert.HasCount(2, wireCalls);
        AssertJson(clockCall, wireCalls[0]!);
        AssertJson(locationCall, wireCalls[1]!);
        JsonNode[] results = sent.Skip(2).Select(message => message!).ToArray();
        CollectionAssert.AreEquivalent(new[] { "clock/Original", "location/Original" }, results.Select(r => r["tool_call_id"]!.GetValue<string>()).ToArray());
        foreach (JsonNode result in results)
        {
            Assert.AreEqual("tool", result["role"]!.GetValue<string>());
            object expected = result["tool_call_id"]!.GetValue<string>() == "clock/Original" ? clock : location;
            AssertJson(JsonSerializer.Serialize(expected), JsonNode.Parse(result["content"]!.GetValue<string>())!);
        }

        if (!middleware)
        {
            CollectionAssert.AreEqual(new[] { "location/Original", "clock/Original" }, results.Select(r => r["tool_call_id"]!.GetValue<string>()).ToArray());
        }

        Assert.AreEqual(middleware ? "auto" : "none", context.Payloads[1]["tool_choice"]!.GetValue<string>());
    }
}