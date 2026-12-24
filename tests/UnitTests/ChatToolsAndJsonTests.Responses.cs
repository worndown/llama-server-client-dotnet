using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace UnitTests;

public sealed partial class ChatToolsAndJsonTests
{
    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("  accompanying text\n")]
    public async Task ToolOnlyAndTextPlusParallelToolResponsesPreserveOrderAndOwnedJson(string? text)
    {
        using Context context = new();
        const string arguments = """
                                 {"Null":null,"bool":true,"number":12345678901234567890,"array":[1,"two"],"object":{"Original":5}}
                                 """;
        JsonObject secondTool = JsonNode.Parse(ToolCall)!.AsObject();
        secondTool["id"] = "call-parallel";
        secondTool["function"]!["arguments"] = arguments;
        string body = Response(text, ToolCall, secondTool.ToJsonString());
        context.Respond = _ => body;

        ChatResponse response = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]).WaitAsync(Watchdog);
        context.Respond = _ => TextResponse;
        await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog);
        context.Dispose();

        Assert.HasCount(1, response.Messages);
        Assert.AreEqual(ChatRole.Assistant, response.Messages[0].Role);
        Assert.AreEqual(text ?? "", response.Text);
        Assert.AreEqual(ChatFinishReason.ToolCalls, response.FinishReason);
        FunctionCallContent[] calls = response.Messages[0].Contents.OfType<FunctionCallContent>().ToArray();
        Assert.HasCount(2, calls);
        Assert.AreEqual("call-original", calls[0].CallId);
        Assert.AreEqual("call-parallel", calls[1].CallId);
        Assert.AreEqual("GetWeather", calls[1].Name);
        Assert.IsNull(calls[0].Exception);
        Assert.IsNull(calls[1].Exception);
        AssertJson(arguments, JsonSerializer.SerializeToNode(calls[1].Arguments)!);
        Assert.IsTrue(calls[1].Arguments!.Values.All(value => value is JsonElement));
        Assert.AreEqual(JsonValueKind.Null, ((JsonElement)calls[1].Arguments!["Null"]!).ValueKind);
        Assert.AreEqual(5, ((JsonElement)calls[1].Arguments!["object"]!).GetProperty("Original").GetInt32());
        AssertJson(secondTool.ToJsonString(), JsonSerializer.SerializeToNode(calls[1].RawRepresentation)!);
        AssertJson(body, JsonSerializer.SerializeToNode(response.RawRepresentation)!);
        if (text is not null)
        {
            Assert.IsInstanceOfType<TextContent>(response.Messages[0].Contents[0]);
        }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("{")]
    [DataRow("{\"value\":}")]
    [DataRow("{\"value\":1} trailing")]
    [DataRow("[]")]
    [DataRow("null")]
    [DataRow("1")]
    [DataRow("true")]
    [DataRow("\"text\"")]
    public async Task InvalidArgumentStringsRemainInspectableWithoutFailingTheResponse(string arguments)
    {
        using Context context = new();
        JsonObject invalid = JsonNode.Parse(ToolCall)!.AsObject();
        invalid["function"]!["arguments"] = arguments;
        context.Respond = _ => Response("Still usable", invalid.ToJsonString(), ToolCall);

        ChatResponse response = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]).WaitAsync(Watchdog);
        context.Dispose();

        Assert.AreEqual("Still usable", response.Text);
        FunctionCallContent[] calls = response.Messages[0].Contents.OfType<FunctionCallContent>().ToArray();
        Assert.HasCount(2, calls);
        Assert.IsInstanceOfType<JsonException>(calls[0].Exception);
        Assert.IsNull(calls[0].Arguments);
        Assert.AreEqual("call-original", calls[0].CallId);
        Assert.AreEqual("GetWeather", calls[0].Name);
        Assert.AreEqual(arguments, ((JsonElement)calls[0].RawRepresentation!).GetProperty("function").GetProperty("arguments").GetString());
        Assert.IsNull(calls[1].Exception);
        Assert.AreEqual("café 🌍", ((JsonElement)calls[1].Arguments!["City"]!).GetString());
    }

    [TestMethod]
    public async Task ParameterlessResponseArgumentsProduceAnEmptyDictionary()
    {
        using Context context = new();
        context.Respond = _ => Response(null, """
                                              {"id":"parameterless-id","type":"function","function":{"name":"Parameterless","arguments":"{}"}}
                                              """);

        ChatResponse response = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]).WaitAsync(Watchdog);
        FunctionCallContent call = response.Messages[0].Contents.OfType<FunctionCallContent>().Single();

        Assert.IsNotNull(call.Arguments);
        Assert.HasCount(0, call.Arguments);
        Assert.IsNull(call.Exception);
    }

    [TestMethod]
    [DataRow("tool_calls", "{}")]
    [DataRow("tool_calls", "1")]
    [DataRow("tool_calls", "\"call\"")]
    [DataRow("tool_calls", "[null]")]
    [DataRow("tool_calls", "[1]")]
    [DataRow("tool_calls", "[{}]")]
    [DataRow("id", null)]
    [DataRow("id", "null")]
    [DataRow("id", "\"\"")]
    [DataRow("id", "\" \"")]
    [DataRow("id", "1")]
    [DataRow("type", null)]
    [DataRow("type", "null")]
    [DataRow("type", "1")]
    [DataRow("type", "\"\"")]
    [DataRow("type", "\"hosted\"")]
    [DataRow("type", "\"Function\"")]
    [DataRow("function", null)]
    [DataRow("function", "null")]
    [DataRow("function", "[]")]
    [DataRow("function", "\"function\"")]
    [DataRow("function", "{}")]
    [DataRow("function.name", null)]
    [DataRow("function.name", "null")]
    [DataRow("function.name", "1")]
    [DataRow("function.name", "\"\"")]
    [DataRow("function.name", "\" \"")]
    [DataRow("function.arguments", null)]
    [DataRow("function.arguments", "null")]
    [DataRow("function.arguments", "{}")]
    [DataRow("function.arguments", "[]")]
    [DataRow("function.arguments", "1")]
    [DataRow("function.arguments", "true")]
    public async Task MalformedToolEnvelopesThrowJsonExceptionAndReleaseTheGate(string field, string? value)
    {
        using Context context = new();
        JsonObject envelope = JsonNode.Parse(Response(null, ToolCall))!.AsObject();
        JsonNode message = envelope["choices"]![0]!["message"]!;
        if (field == "tool_calls")
        {
            message[field] = JsonNode.Parse(value!);
        }
        else
        {
            string[] path = field.Split('.');
            JsonObject parent = message["tool_calls"]![0]!.AsObject();
            if (path.Length == 2)
            {
                parent = parent[path[0]]!.AsObject();
            }

            if (value is null)
            {
                parent.Remove(path[^1]);
            }
            else
            {
                parent[path[^1]] = JsonNode.Parse(value);
            }
        }

        context.Respond = _ => envelope.ToJsonString();
        await Assert.ThrowsExactlyAsync<JsonException>(() => context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]).WaitAsync(Watchdog));
        context.Respond = _ => TextResponse;
        Assert.AreEqual("Done", (await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog)).Text);
        Assert.HasCount(2, context.Payloads);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("null")]
    [DataRow("[]")]
    public async Task AbsentNullAndEmptyToolArraysKeepEarlierTextBehavior(string? tools)
    {
        using Context context = new();
        JsonObject envelope = JsonNode.Parse(TextResponse)!.AsObject();
        if (tools is not null)
        {
            envelope["choices"]![0]!["message"]!["tool_calls"] = JsonNode.Parse(tools);
        }

        context.Respond = _ => envelope.ToJsonString();

        ChatResponse response = await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")]).WaitAsync(Watchdog);

        Assert.AreEqual("Done", response.Text);
        Assert.HasCount(1, response.Messages[0].Contents);
        Assert.IsInstanceOfType<TextContent>(response.Messages[0].Contents[0]);
    }

    [TestMethod]
    [DataRow("text", "{\"type\":\"text\"}")]
    [DataRow("json", "{\"type\":\"json_object\"}")]
    public void TextAndSchemaFreeJsonFormatsOverrideNativeFormats(string kind, string expected)
    {
        using Context context = new();
        JsonObject raw = new() { ["response_format"] = new JsonObject { ["type"] = "json_schema", ["json_schema"] = new JsonObject() } };
        ChatOptions options = new()
        {
            RawRepresentationFactory = _ => raw,
            AdditionalProperties = new AdditionalPropertiesDictionary { ["response_format"] = new JsonObject { ["type"] = "native" } },
            ResponseFormat = kind == "text" ? ChatResponseFormat.Text : ChatResponseFormat.Json
        };

        AssertJson(expected, context.Build([new ChatMessage(ChatRole.User, "text")], options)["response_format"]!);
        Assert.AreEqual("json_schema", raw["response_format"]!["type"]!.GetValue<string>());
        Assert.AreEqual("native", ((JsonObject)options.AdditionalProperties!["response_format"]!)["type"]!.GetValue<string>());
    }

    [TestMethod]
    [DataRow(null, null)]
    [DataRow("OriginalName", "  description\n")]
    public void SchemaWrappersPreserveProvidedSchemaNameAndDescription(string? name, string? description)
    {
        using Context context = new();
        using JsonDocument schema = JsonDocument.Parse(InputSchema);
        ChatOptions options = new()
        {
            ResponseFormat = new ChatResponseFormatJson(schema.RootElement, name, description),
            AdditionalProperties = new AdditionalPropertiesDictionary { ["response_format"] = new JsonObject { ["type"] = "json_object" } }
        };
        JsonObject format = context.Build([new ChatMessage(ChatRole.User, "text")], options)["response_format"]!.AsObject();

        Assert.AreEqual("json_schema", format["type"]!.GetValue<string>());
        Assert.AreEqual(name ?? "response", format["json_schema"]!["name"]!.GetValue<string>());
        AssertJson(InputSchema, format["json_schema"]!["schema"]!);
        Assert.AreEqual(description is not null, format["json_schema"]!.AsObject().ContainsKey("description"));
        if (description is not null)
        {
            Assert.AreEqual(description, format["json_schema"]!["description"]!.GetValue<string>());
        }

        Assert.IsFalse(format["json_schema"]!.AsObject().ContainsKey("strict"));
        Assert.AreEqual(name, ((ChatResponseFormatJson)options.ResponseFormat).SchemaName);
        AssertJson(InputSchema, JsonSerializer.SerializeToNode(schema.RootElement)!);
    }

    [TestMethod]
    [DataRow("true")]
    [DataRow("false")]
    [DataRow("{\"type\":\"array\",\"items\":{\"type\":\"string\"}}")]
    public void OutputSchemasAreNotRewritten(string schema)
    {
        using Context context = new();
        ChatOptions options = new() { ResponseFormat = new ChatResponseFormatJson(JsonSerializer.Deserialize<JsonElement>(schema)) };
        AssertJson(schema, context.Build([new ChatMessage(ChatRole.User, "text")], options)["response_format"]!["json_schema"]!["schema"]!);
    }

    [TestMethod]
    public void UnsetTypedFormatPreservesNativeSchemaAndAdditionalPropertiesPrecedence()
    {
        using Context context = new();
        JsonObject raw = new() { ["response_format"] = new JsonObject { ["type"] = "text" } };
        JsonObject native = JsonNode.Parse($$$$"""
                                               {"type":"json_schema","json_schema":{"name":"native","description":"native description","strict":true,"schema":{{{{InputSchema}}}}}}
                                               """)!.AsObject();
        string original = native.ToJsonString();

        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, "text")], new ChatOptions
        {
            RawRepresentationFactory = _ => raw, AdditionalProperties = new AdditionalPropertiesDictionary { ["response_format"] = native }
        });
        payload["response_format"]!["json_schema"]!["schema"]!["type"] = "changed";

        Assert.AreEqual(original, native.ToJsonString());
        Assert.AreEqual("text", raw["response_format"]!["type"]!.GetValue<string>());
        AssertJson(original, context.Build([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { AdditionalProperties = new AdditionalPropertiesDictionary { ["response_format"] = native } })["response_format"]!);
    }

    [TestMethod]
    [DataRow("default", "object")]
    [DataRow("auto", "schema")]
    [DataRow("any", "schema")]
    [DataRow("specific", "object")]
    public async Task ActiveToolsWithJsonConstraintsPreserveTheRequestAndPropagateHttp400Details(string mode, string format)
    {
        using Context context = new();
        context.Status = HttpStatusCode.BadRequest;
        context.Respond = _ => """{"error":{"code":400,"type":"invalid_request_error","message":"tools and JSON constraints are incompatible"}}""";
        ChatOptions options = new()
        {
            Tools = [Declaration()], ToolMode = Mode(mode),
            ResponseFormat = format == "object" ? ChatResponseFormat.Json : new ChatResponseFormatJson(JsonSerializer.Deserialize<JsonElement>(InputSchema))
        };

        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")], options).WaitAsync(Watchdog));

        Assert.AreEqual(HttpStatusCode.BadRequest, error.StatusCode);
        StringAssert.Contains(error.Message, "tools and JSON constraints are incompatible");
        StringAssert.Contains(error.Message, "400");
        Assert.HasCount(1, context.Payloads[0]["tools"]!.AsArray());
        Assert.AreEqual(format == "object" ? "json_object" : "json_schema", context.Payloads[0]["response_format"]!["type"]!.GetValue<string>());
        Assert.IsTrue(JsonNode.DeepEquals(context.Build([new ChatMessage(ChatRole.User, "text")], options), context.Payloads[0]));
        context.Status = HttpStatusCode.OK;
        context.Respond = _ => TextResponse;
        Assert.AreEqual("Done", (await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog)).Text);
    }
}