using System.Text.Json;
using System.Text.Json.Nodes;
using LLamaServerClient;
using LLamaServerClient.Chat;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatToolsAndJsonTests
{
    [TestMethod]
    public void AssistantHistoryPreservesTextParallelCallIdentitiesAndJsonArguments()
    {
        using Context context = new();
        Dictionary<string, object?> arguments = new()
        {
            ["OriginalName"] = "café 🌍", ["nested"] = JsonNode.Parse("""{"array":[null,true,2]}""")
        };
        ChatMessage message = new(ChatRole.Assistant,
        [
            new TextContent(" first "), new FunctionCallContent("call-1/Original", "GetWeather", arguments),
            new TextContent("second\n"), new FunctionCallContent("call-2", "Parameterless", null)
        ]) { AuthorName = "assistant name" };

        JsonObject payload = context.Build([message]);

        AssertJson("""
                   [{"role":"assistant","name":"assistant name","content":" first second\n","tool_calls":[
                     {"id":"call-1/Original","type":"function","function":{"name":"GetWeather","arguments":{"OriginalName":"café 🌍","nested":{"array":[null,true,2]}}}},
                     {"id":"call-2","type":"function","function":{"name":"Parameterless","arguments":{}}}]}]
                   """, ParseHistoryArguments(payload["messages"]!));
        Assert.HasCount(4, message.Contents);
        Assert.AreEqual(" first ", ((TextContent)message.Contents[0]).Text);
        Assert.AreEqual("café 🌍", arguments["OriginalName"]);
    }

    [TestMethod]
    public void ToolOnlyAssistantHistoryUsesEmptyTextAndEmptyObjectForNullArguments()
    {
        using Context context = new();
        AssertJson("""
                   [{"role":"assistant","content":"","tool_calls":[
                     {"id":"original-id","type":"function","function":{"name":"Parameterless","arguments":"{}"}}]}]
                   """, context.Build([new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("original-id", "Parameterless")])])["messages"]!);
    }

    [TestMethod]
    public void FunctionResultsExpandInOrderAndKeepStringsJsonAndNullContracts()
    {
        using Context context = new();
        ChatMessage results = new(ChatRole.Tool,
        [
            new FunctionResultContent("call-1", "  original\n{not JSON} café 🌍"),
            new FunctionResultContent("call-2", new Dictionary<string, object?> { ["OriginalName"] = new object?[] { null, true, 2 } }),
            new FunctionResultContent("call-3", null),
            new FunctionResultContent("call-4", JsonNode.Parse("""{"nested":{"value":1}}""")),
            new FunctionResultContent("call-5", 7),
            new FunctionResultContent("call-6", false)
        ]) { AuthorName = "tool author" };

        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, "before"), results, new ChatMessage(ChatRole.Assistant, "after")]);

        AssertJson("""
                   [{"role":"user","content":"before"},
                    {"role":"tool","name":"tool author","tool_call_id":"call-1","content":"  original\n{not JSON} café 🌍"},
                    {"role":"tool","name":"tool author","tool_call_id":"call-2","content":"{\"OriginalName\":[null,true,2]}"},
                    {"role":"tool","name":"tool author","tool_call_id":"call-3","content":""},
                    {"role":"tool","name":"tool author","tool_call_id":"call-4","content":"{\"nested\":{\"value\":1}}"},
                    {"role":"tool","name":"tool author","tool_call_id":"call-5","content":"7"},
                    {"role":"tool","name":"tool author","tool_call_id":"call-6","content":"false"},
                    {"role":"assistant","content":"after"}]
                   """, payload["messages"]!);
        Assert.HasCount(6, results.Contents);
    }

    [TestMethod]
    [DataRow("user")]
    [DataRow("assistant")]
    [DataRow("tool")]
    public void FunctionResultContentDeterminesItsWireRole(string role)
    {
        using Context context = new();
        AssertJson("""[{"role":"tool","tool_call_id":"original","content":"result"}]""",
            context.Build([new ChatMessage(new ChatRole(role), [new FunctionResultContent("original", "result")])])["messages"]!);
    }

    [TestMethod]
    [DataRow("text")]
    [DataRow("empty-text")]
    [DataRow("call")]
    public void AmbiguousFunctionResultMixturesFailExplicitly(string kind)
    {
        using Context context = new();
        AIContent unrelated = kind == "call" ? new FunctionCallContent("other", "function") : new TextContent(kind == "text" ? "unrelated" : "");

        Assert.ThrowsExactly<ArgumentException>(() => context.Build(
            [new ChatMessage(ChatRole.Assistant, [new FunctionResultContent("call", "result"), unrelated])]));
        Assert.AreEqual(0, context.Payloads.Count);
    }

    [TestMethod]
    [DataRow("user")]
    [DataRow("system")]
    [DataRow("tool")]
    public void FunctionCallsRequireAssistantHistory(string role)
    {
        using Context context = new();
        Assert.ThrowsExactly<ArgumentException>(() => context.Build(
            [new ChatMessage(new ChatRole(role), [new FunctionCallContent("call", "function")])]));
    }

    [TestMethod]
    [DataRow("call-id", "")]
    [DataRow("call-id", " \t")]
    [DataRow("call-name", "")]
    [DataRow("call-name", " \t")]
    [DataRow("result-id", "")]
    [DataRow("result-id", " \t")]
    public void FunctionHistoryRequiresUsableIdentities(string field, string value)
    {
        using Context context = new();
        AIContent content = field == "result-id" ? new FunctionResultContent(value, "result") : new FunctionCallContent(field == "call-id" ? value : "original-id", field == "call-name" ? value : "OriginalName");

        Assert.ThrowsExactly<ArgumentException>(() => context.Build([new ChatMessage(ChatRole.Assistant, [content])]));
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("null")]
    [DataRow("empty")]
    [DataRow("whitespace")]
    [DataRow("number")]
    [DataRow("object")]
    public void PlainToolTextRequiresAUsableCallId(string kind)
    {
        using Context context = new();
        ChatMessage message = new(ChatRole.Tool, "result");
        if (kind != "missing")
        {
            message.AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["tool_call_id"] = kind switch
                {
                    "null" => null, "empty" => "", "whitespace" => " \t", "number" => 1, _ => new JsonObject()
                }
            };
        }

        Assert.ThrowsExactly<ArgumentException>(() => context.Build([message]));
    }

    [TestMethod]
    [DataRow("string")]
    [DataRow("element")]
    [DataRow("node")]
    public void PlainToolTextPreservesCallIdFromNativeStringRepresentations(string kind)
    {
        using Context context = new();
        ChatMessage message = new(ChatRole.Tool, [new TextContent("a"), new TextContent("b")])
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["tool_call_id"] = kind switch
                {
                    "string" => "original-ID", "element" => JsonSerializer.SerializeToElement("original-ID"), _ => JsonValue.Create("original-ID")
                }
            }
        };

        AssertJson("""[{"role":"tool","tool_call_id":"original-ID","content":"ab"}]""", context.Build([message])["messages"]!);
    }

    [TestMethod]
    public void PlainToolCallIdsAreCopiedBeforeWaitingAndBuilding()
    {
        using Context context = new();
        JsonValue id = JsonValue.Create("original-id")!;
        ChatMessage message = new(ChatRole.Tool, "result") { AdditionalProperties = new AdditionalPropertiesDictionary { ["tool_call_id"] = id } };
        ChatCompletionRequestBuilder builder = new(context.Model, [message], null, false);
        Assert.AreSame(id, message.AdditionalProperties["tool_call_id"]);
        message.AdditionalProperties["tool_call_id"] = "changed";
        message.Contents.Clear();

        AssertJson("""[{"role":"tool","tool_call_id":"original-id","content":"result"}]""", builder.Build(ModelModalities.Text)["messages"]!);
    }

    [TestMethod]
    public void SnapshotsOwnCallArgumentsResultsDefinitionsAndFormatsAcrossRepeatedBuilds()
    {
        using Context context = new();
        using JsonDocument schema = JsonDocument.Parse(InputSchema);
        AIFunctionDeclaration declaration = AIFunctionFactory.CreateDeclaration("GetWeather", "description", schema.RootElement);
        JsonObject nested = new() { ["value"] = 1 };
        Dictionary<string, object?> arguments = new() { ["Original"] = nested };
        Dictionary<string, object?> result = new() { ["Original"] = nested };
        FunctionCallContent call = new("call-id", "GetWeather", arguments);
        FunctionResultContent functionResult = new("call-id", result);
        ChatMessage assistant = new(ChatRole.Assistant, [call]);
        ChatMessage tool = new(ChatRole.Tool, [functionResult]);
        ChatOptions options = new() { Tools = [declaration], ResponseFormat = new ChatResponseFormatJson(schema.RootElement, "Original") };
        int enumerations = 0;

        IEnumerable<ChatMessage> Messages()
        {
            Assert.AreEqual(1, ++enumerations);
            yield return assistant;
            yield return tool;
        }

        ChatCompletionRequestBuilder builder = new(context.Model, Messages(), options, false);
        JsonObject first = builder.Build(ModelModalities.Text);
        string original = first.ToJsonString();
        Assert.AreEqual(1, nested["value"]!.GetValue<int>());
        Assert.AreSame(result, functionResult.Result);
        Assert.HasCount(1, options.Tools);
        nested["value"] = 2;
        arguments.Clear();
        functionResult.Result = "changed";
        assistant.Contents.Clear();
        tool.AdditionalProperties = new AdditionalPropertiesDictionary { ["tool_call_id"] = "changed" };
        options.Tools.Clear();
        options.ResponseFormat = ChatResponseFormat.Text;
        schema.Dispose();
        first["tools"]![0]!["function"]!["parameters"]!["type"] = "changed";
        first["response_format"]!["json_schema"]!["schema"]!["type"] = "changed";
        first["messages"]![0]!["tool_calls"]![0]!["id"] = "changed";

        AssertJson(original, builder.Build(ModelModalities.Text));
        Assert.AreEqual(1, enumerations);
    }

    [TestMethod]
    public async Task TwoRequestConversationRoundTripsTheSameCallIdAndArgumentAndResultJson()
    {
        using Context context = new();
        context.Respond = request => request == 1 ? Response("Checking now.", ToolCall) : TextResponse;
        ChatOptions options = new() { Tools = [Declaration()] };
        List<ChatMessage> history = [new(ChatRole.User, "weather")];

        ChatResponse first = await context.Model.GetResponseAsync(history, options).WaitAsync(Watchdog);
        FunctionCallContent call = first.Messages[0].Contents.OfType<FunctionCallContent>().Single();
        history.AddRange(first.Messages);
        history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, new Dictionary<string, object?> { ["TemperatureC"] = 21 })]));
        ChatResponse second = await context.Model.GetResponseAsync(history, options).WaitAsync(Watchdog);

        Assert.AreEqual("call-original", call.CallId);
        Assert.AreEqual("GetWeather", call.Name);
        Assert.AreEqual("café 🌍", ((JsonElement)call.Arguments!["City"]!).GetString());
        Assert.AreEqual(2, ((JsonElement)call.Arguments["days"]!).GetInt32());
        Assert.IsNull(call.Exception);
        Assert.AreEqual("Done", second.Text);
        Assert.HasCount(2, context.Payloads);
        JsonNode wireCall = context.Payloads[1]["messages"]![1]!["tool_calls"]![0]!;
        Assert.AreEqual(call.CallId, wireCall["id"]!.GetValue<string>());
        Assert.AreEqual(call.Name, wireCall["function"]!["name"]!.GetValue<string>());
        AssertJson("""{"City":"café 🌍","days":2}""", JsonNode.Parse(wireCall["function"]!["arguments"]!.GetValue<string>())!);
        Assert.AreEqual("Checking now.", context.Payloads[1]["messages"]![1]!["content"]!.GetValue<string>());
        AssertJson("""{"role":"tool","tool_call_id":"call-original","content":"{\"TemperatureC\":21}"}""",
            context.Payloads[1]["messages"]![2]!);
        Assert.HasCount(1, context.Payloads[0]["messages"]!.AsArray());
    }

    private static JsonNode ParseHistoryArguments(JsonNode messages)
    {
        JsonNode normalized = messages.DeepClone();
        foreach (JsonNode? message in normalized.AsArray())
        {
            if (message?["tool_calls"] is JsonArray calls)
            {
                foreach (JsonNode? call in calls)
                {
                    JsonNode function = call!["function"]!;
                    function["arguments"] = JsonNode.Parse(function["arguments"]!.GetValue<string>());
                }
            }
        }

        return normalized;
    }
}