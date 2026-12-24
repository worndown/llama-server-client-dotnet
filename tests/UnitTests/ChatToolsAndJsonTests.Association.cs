using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatToolsAndJsonTests
{
    [TestMethod]
    [DataRow(false, "reversed")]
    [DataRow(true, "reversed")]
    [DataRow(false, "sequential")]
    [DataRow(true, "sequential")]
    public async Task SameFunctionCallsAndResultAssociation(bool streaming, string variant)
    {
        const string firstCall = """
                                 {"id":"first-call/Original","type":"function","function":{"name":"calculate","arguments":"{\"a\":17,\"b\":25}"}}
                                 """;
        const string secondCall = """
                                  {"id":"second-call/Original","type":"function","function":{"name":"calculate","arguments":"{\"a\":8,\"b\":9}"}}
                                  """;

        // The SDK must preserve server text, even when it assigns the sums incorrectly.
        const string finalText = """
                                 {"first":17,"second":42,"receipt":"CALC-CEDAR-91"}
                                 """;
        bool reversed = variant == "reversed";
        using Context context = new();
        JsonObject finalEnvelope = JsonNode.Parse(TextResponse)!.AsObject();
        finalEnvelope["choices"]![0]!["message"]!["content"] = finalText;
        string[] responses = reversed
            ? [Response(null, firstCall, secondCall), finalEnvelope.ToJsonString()]
            : [Response(null, firstCall), Response(null, secondCall), finalEnvelope.ToJsonString()];
        context.Respond = request => streaming ? AsEventStream(responses[request - 1]) : responses[request - 1];
        ChatOptions options = new()
        {
            Tools =
            [
                AIFunctionFactory.CreateDeclaration("calculate", "Add two integers.",
                    JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"a":{"type":"integer"},"b":{"type":"integer"}},"required":["a","b"]}"""))
            ],
            ToolMode = ChatToolMode.Auto,
            AllowMultipleToolCalls = reversed
        };
        List<ChatMessage> history = [new(ChatRole.User, "Call calculate twice: (17,25) and (8,9).")];

        Task<ChatResponse> InferAsync() => (streaming
            ? context.Model.GetStreamingResponseAsync(history, options).ToChatResponseAsync()
            : context.Model.GetResponseAsync(history, options)).WaitAsync(Watchdog);

        ChatResponse first = await InferAsync();
        Assert.AreEqual(ChatFinishReason.ToolCalls, first.FinishReason);
        FunctionCallContent[] calls = first.Messages[0].Contents.OfType<FunctionCallContent>().ToArray();
        Assert.HasCount(reversed ? 2 : 1, calls);
        AssertAssociationCall(calls[0], firstCall);
        history.AddRange(first.Messages);
        if (reversed)
        {
            AssertAssociationCall(calls[1], secondCall);
            history.Add(new ChatMessage(ChatRole.Tool, [AssociationResult(calls[1]), AssociationResult(calls[0])]));
        }
        else
        {
            history.Add(new ChatMessage(ChatRole.Tool, [AssociationResult(calls[0])]));
            ChatResponse second = await InferAsync();
            Assert.AreEqual(ChatFinishReason.ToolCalls, second.FinishReason);
            FunctionCallContent call = second.Messages[0].Contents.OfType<FunctionCallContent>().Single();
            AssertAssociationCall(call, secondCall);
            history.AddRange(second.Messages);
            history.Add(new ChatMessage(ChatRole.Tool, [AssociationResult(call)]));
        }

        options.ToolMode = ChatToolMode.None;
        options.ResponseFormat = ChatResponseFormat.Json;
        ChatResponse final = await InferAsync();

        Assert.AreEqual(ChatFinishReason.Stop, final.FinishReason);
        Assert.AreEqual(finalText, final.Text);
        Assert.HasCount(responses.Length, context.Payloads);
        AssertJson("""[{"role":"user","content":"Call calculate twice: (17,25) and (8,9)."}]""",
            context.Payloads[0]["messages"]!);
        JsonNode finalHistory = ParseHistoryArguments(context.Payloads[^1]["messages"]!);
        AssertJson(reversed
            ? """
              [{"role":"user","content":"Call calculate twice: (17,25) and (8,9)."},
               {"role":"assistant","content":"","tool_calls":[
                 {"id":"first-call/Original","type":"function","function":{"name":"calculate","arguments":{"a":17,"b":25}}},
                 {"id":"second-call/Original","type":"function","function":{"name":"calculate","arguments":{"a":8,"b":9}}}]},
               {"role":"tool","tool_call_id":"second-call/Original","content":"{\"sum\":17,\"receipt\":\"CALC-CEDAR-91\"}"},
               {"role":"tool","tool_call_id":"first-call/Original","content":"{\"sum\":42,\"receipt\":\"CALC-CEDAR-91\"}"}]
              """
            : """
              [{"role":"user","content":"Call calculate twice: (17,25) and (8,9)."},
               {"role":"assistant","content":"","tool_calls":[
                 {"id":"first-call/Original","type":"function","function":{"name":"calculate","arguments":{"a":17,"b":25}}}]},
               {"role":"tool","tool_call_id":"first-call/Original","content":"{\"sum\":42,\"receipt\":\"CALC-CEDAR-91\"}"},
               {"role":"assistant","content":"","tool_calls":[
                 {"id":"second-call/Original","type":"function","function":{"name":"calculate","arguments":{"a":8,"b":9}}}]},
               {"role":"tool","tool_call_id":"second-call/Original","content":"{\"sum\":17,\"receipt\":\"CALC-CEDAR-91\"}"}]
              """, finalHistory);
        if (!reversed)
        {
            AssertJson(new JsonArray(finalHistory.AsArray().Take(3).Select(message => message!.DeepClone()).ToArray()).ToJsonString(),
                ParseHistoryArguments(context.Payloads[1]["messages"]!));
        }

        foreach (JsonObject payload in context.Payloads)
        {
            Assert.AreEqual(streaming, payload["stream"]!.GetValue<bool>());
            Assert.AreEqual(reversed, payload["parallel_tool_calls"]!.GetValue<bool>());
        }

        Assert.AreEqual("auto", context.Payloads[0]["tool_choice"]!.GetValue<string>());
        Assert.AreEqual("none", context.Payloads[^1]["tool_choice"]!.GetValue<string>());
        AssertJson("""{"type":"json_object"}""", context.Payloads[^1]["response_format"]!);
        FunctionResultContent[] originalResults = history.SelectMany(message => message.Contents).OfType<FunctionResultContent>().ToArray();
        CollectionAssert.AreEqual(reversed ? new[] { "second-call/Original", "first-call/Original" } : new[] { "first-call/Original", "second-call/Original" },
            originalResults.Select(result => result.CallId).ToArray());
        AssertAssociationCall(calls[0], firstCall);
        Assert.HasCount(reversed ? 2 : 1, first.Messages[0].Contents.OfType<FunctionCallContent>().ToArray());
    }

    private static void AssertAssociationCall(FunctionCallContent call, string expected)
    {
        JsonNode raw = JsonNode.Parse(expected)!;
        Assert.AreEqual(raw["id"]!.GetValue<string>(), call.CallId);
        Assert.AreEqual("calculate", call.Name);
        Assert.IsNull(call.Exception);
        AssertJson(raw["function"]!["arguments"]!.GetValue<string>(), JsonSerializer.SerializeToNode(call.Arguments)!);
        JsonNode original = JsonSerializer.SerializeToNode(call.RawRepresentation)!;

        // Streamed call representations also retain their SSE index.
        original.AsObject().Remove("index");
        AssertJson(expected, original);
    }

    private static FunctionResultContent AssociationResult(FunctionCallContent call)
        => new(call.CallId, new
        {
            sum = ((JsonElement)call.Arguments!["a"]!).GetInt32() + ((JsonElement)call.Arguments["b"]!).GetInt32(),
            receipt = "CALC-CEDAR-91"
        });

    private static string AsEventStream(string response)
    {
        JsonObject envelope = JsonNode.Parse(response)!.AsObject();
        JsonNode choice = envelope["choices"]![0]!;
        JsonNode message = choice["message"]!.DeepClone();
        string finish = choice["finish_reason"]!.GetValue<string>();
        if (message["tool_calls"] is JsonArray calls)
        {
            for (int i = 0; i < calls.Count; i++)
            {
                calls[i]!["index"] = i;
            }
        }

        choice.AsObject().Remove("message");
        choice["delta"] = message;
        choice["finish_reason"] = null;
        string initial = envelope.ToJsonString();
        choice["delta"] = new JsonObject();
        choice["finish_reason"] = finish;
        return $"data: {initial}\n\ndata: {envelope.ToJsonString()}\n\ndata: [DONE]\n\n";
    }
}