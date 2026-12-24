using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.DTO;
using LLamaServerClient.Transport;
using Microsoft.Extensions.AI;

namespace UnitTests;

[TestClass]
[TestCategory("ChatToolsAndJson")]
public sealed partial class ChatToolsAndJsonTests
{
    private const string TextResponse = """
                                        {"id":"chat-123","model":"server-model","created":1735689600,
                                         "choices":[{"index":0,"message":{"role":"assistant","content":"Done"},"finish_reason":"stop"}]}
                                        """;

    private const string ToolCall = """
                                    {"id":"call-original","type":"function","function":{"name":"GetWeather","arguments":"{\"City\":\"café 🌍\",\"days\":2}"}}
                                    """;

    private const string InputSchema = """
                                       {"$schema":"https://json-schema.org/draft/2020-12/schema","type":"object",
                                        "properties":{"City":{"type":"string","description":"A city"},"days":{"type":"integer","default":2}},
                                        "required":["City"],"additionalProperties":false,"$defs":{"extra":{"enum":[null,true,5]}}}
                                       """;

    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [TestMethod]
    [DataRow("default", "\"auto\"")]
    [DataRow("auto", "\"auto\"")]
    [DataRow("none", "\"none\"")]
    [DataRow("any", "\"required\"")]
    [DataRow("specific", "{\"type\":\"function\",\"function\":{\"name\":\"GetWeather\"}}")]
    public void FunctionDefinitionsAndEveryToolModeHaveExactWireForms(string mode, string expectedChoice)
    {
        using Context context = new();
        AIFunctionDeclaration declaration = Declaration();
        AIFunction function = AIFunctionFactory.Create((Func<string>)(() => throw new AssertFailedException("The client must not invoke functions.")),
            "Parameterless", "  Original description\n");
        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, "weather")], new ChatOptions
        {
            Tools = [declaration, function], ToolMode = Mode(mode), AllowMultipleToolCalls = false
        });

        AssertJson($$$$"""
                       {"model":"test-model","stream":false,"messages":[{"role":"user","content":"weather"}],
                        "tools":[{"type":"function","function":{"name":"GetWeather","description":"  Original weather description\n","parameters":{{{{InputSchema}}}}}},
                                 {"type":"function","function":{"name":"Parameterless","description":"  Original description\n","parameters":{{{{function.JsonSchema.GetRawText()}}}}}}],
                        "tool_choice":{{{{expectedChoice}}}},"parallel_tool_calls":false}
                       """, payload);
        Assert.AreEqual(0, context.Payloads.Count);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(false)]
    [DataRow(true)]
    public void MultipleCallConfigurationMapsOnlyWhenSupplied(bool? multiple)
    {
        using Context context = new();
        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, "text")], new ChatOptions { AllowMultipleToolCalls = multiple });

        Assert.AreEqual(multiple is not null, payload.ContainsKey("parallel_tool_calls"));
        if (multiple is not null)
        {
            Assert.AreEqual(multiple.Value, payload["parallel_tool_calls"]!.GetValue<bool>());
        }

        Assert.IsFalse(payload.ContainsKey("tools"));
        Assert.IsFalse(payload.ContainsKey("tool_choice"));
    }

    [TestMethod]
    [DataRow("auto", "auto")]
    [DataRow("none", "none")]
    public void OptionalToolModesWorkWithoutTools(string mode, string expected)
    {
        using Context context = new();
        Assert.AreEqual(expected, context.Build([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { ToolMode = Mode(mode) })["tool_choice"]!.GetValue<string>());
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("true")]
    [DataRow("false")]
    public void SuppliedFunctionSchemasRemainUnchanged(string schema)
    {
        using Context context = new();
        using JsonDocument document = JsonDocument.Parse(schema);
        AIFunctionDeclaration function = AIFunctionFactory.CreateDeclaration("Original", "", document.RootElement);
        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, "text")], new ChatOptions { Tools = [function] });

        AssertJson(schema, payload["tools"]![0]!["function"]!["parameters"]!);
    }

    [TestMethod]
    public void UnspecifiedFunctionSchemaUsesAnEmptyObject()
    {
        using Context context = new();
        AssertJson("{}", context.Build([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { Tools = [new UnspecifiedSchemaFunction()] })["tools"]![0]!["function"]!["parameters"]!);
    }

    [TestMethod]
    [DataRow("hosted-search")]
    [DataRow("hosted-code")]
    [DataRow("other")]
    public void UnsupportedToolsFailEvenWhenToolModeIsNone(string kind)
    {
        using Context context = new();
        AITool tool = kind switch
        {
            "hosted-search" => new HostedWebSearchTool(),
            "hosted-code" => new HostedCodeInterpreterTool(),
            _ => new UnsupportedTool()
        };

        Assert.ThrowsExactly<NotSupportedException>(() => context.Build([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { Tools = [Declaration(), tool], ToolMode = ChatToolMode.None }));
        Assert.AreEqual(0, context.Payloads.Count);
    }

    [TestMethod]
    [DataRow("any", "absent")]
    [DataRow("any", "empty")]
    [DataRow("specific", "absent")]
    [DataRow("specific", "empty")]
    [DataRow("specific", "missing")]
    [DataRow("specific", "case")]
    [DataRow("specific", "duplicate")]
    public void RequiredModesRejectMissingOrAmbiguousFunctions(string mode, string tools)
    {
        using Context context = new();
        IList<AITool>? supplied = tools switch
        {
            "absent" => null,
            "empty" => [],
            "missing" => [Declaration("Other")],
            "case" => [Declaration("getweather")],
            _ => [Declaration(), Declaration()]
        };

        ArgumentException error = Assert.ThrowsExactly<ArgumentException>(() => context.Build([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { Tools = supplied, ToolMode = Mode(mode) }));
        StringAssert.Contains(error.Message, "require");
        Assert.AreEqual(0, context.Payloads.Count);
    }

    [TestMethod]
    public void NullToolsAreRejectedExplicitly()
    {
        using Context context = new();
        Assert.ThrowsExactly<ArgumentException>(() => context.Build([new ChatMessage(ChatRole.User, "text")], new ChatOptions { Tools = [null!] }));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(" \t")]
    public void FunctionDeclarationsRequireUsableNames(string name)
    {
        using Context context = new();
        Assert.ThrowsExactly<ArgumentException>(() => context.Build([new ChatMessage(ChatRole.User, "text")],
            new ChatOptions { Tools = [new UnspecifiedSchemaFunction(name)] }));
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("{}")]
    [DataRow("[]")]
    [DataRow("[null]")]
    [DataRow("[{\"type\":\"hosted\"}]")]
    [DataRow("[{\"type\":\"function\",\"function\":{\"name\":\" \"}}]")]
    public void RequiredModesRejectUnusableNativeTools(string tools)
    {
        using Context context = new();
        Assert.ThrowsExactly<ArgumentException>(() => context.Build([new ChatMessage(ChatRole.User, "text")], new ChatOptions
        {
            ToolMode = ChatToolMode.RequireAny, AdditionalProperties = new AdditionalPropertiesDictionary { ["tools"] = JsonNode.Parse(tools) }
        }));
    }

    [TestMethod]
    public void TypedToolsChoicesAndMultipleCallsOverrideNativeFieldsWithoutChangingInputs()
    {
        using Context context = new();
        JsonObject raw = JsonNode.Parse("""
                                        {"tools":[{"type":"hosted"}],"tool_choice":"none","parallel_tool_calls":false}
                                        """)!.AsObject();
        string original = raw.ToJsonString();
        ChatOptions options = new()
        {
            RawRepresentationFactory = _ => raw,
            AdditionalProperties = new AdditionalPropertiesDictionary { ["tools"] = new JsonArray(), ["tool_choice"] = "required", ["parallel_tool_calls"] = false },
            Tools = [Declaration()], ToolMode = ChatToolMode.Auto, AllowMultipleToolCalls = true
        };

        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, "text")], options);

        Assert.AreEqual("GetWeather", payload["tools"]![0]!["function"]!["name"]!.GetValue<string>());
        Assert.AreEqual("auto", payload["tool_choice"]!.GetValue<string>());
        Assert.IsTrue(payload["parallel_tool_calls"]!.GetValue<bool>());
        Assert.AreEqual(original, raw.ToJsonString());
        Assert.AreEqual("required", options.AdditionalProperties!["tool_choice"]);
        Assert.HasCount(1, options.Tools!);
    }

    [TestMethod]
    public void UnsetTypedToolFieldsPreserveNativeOptionsAndRequiredChoicesUseEffectiveTools()
    {
        using Context context = new();
        JsonObject native = JsonNode.Parse("""
                                           {"tools":[{"type":"function","function":{"name":"GetWeather","parameters":{}}}],
                                            "tool_choice":"none","parallel_tool_calls":false}
                                           """)!.AsObject();
        ChatOptions options = new() { RawRepresentationFactory = _ => native };
        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, "text")], options);
        foreach (KeyValuePair<string, JsonNode?> property in native)
        {
            Assert.IsTrue(JsonNode.DeepEquals(property.Value, payload[property.Key]));
        }

        options.Tools = [Declaration()];
        Assert.AreEqual("none", context.Build([new ChatMessage(ChatRole.User, "text")], options)["tool_choice"]!.GetValue<string>());
        options.Tools = null;
        options.ToolMode = ChatToolMode.RequireSpecific("GetWeather");
        AssertJson("""{"type":"function","function":{"name":"GetWeather"}}""",
            context.Build([new ChatMessage(ChatRole.User, "text")], options)["tool_choice"]!);
    }

    private static ChatToolMode? Mode(string mode) => mode switch
    {
        "default" => null,
        "auto" => ChatToolMode.Auto,
        "none" => ChatToolMode.None,
        "any" => ChatToolMode.RequireAny,
        "specific" => ChatToolMode.RequireSpecific("GetWeather"),
        _ => throw new AssertFailedException("Unsupported test mode.")
    };

    private static AIFunctionDeclaration Declaration(string name = "GetWeather")
        => AIFunctionFactory.CreateDeclaration(name, "  Original weather description\n", JsonSerializer.Deserialize<JsonElement>(InputSchema));

    private static void AssertJson(string expected, JsonNode actual)
        => Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"Unexpected JSON: {actual.ToJsonString()}");

    private static string Response(string? text, params string[] calls)
    {
        JsonObject envelope = JsonNode.Parse(TextResponse)!.AsObject();
        envelope["choices"]![0]!["finish_reason"] = "tool_calls";
        JsonNode message = envelope["choices"]![0]!["message"]!;
        message["content"] = text;
        message["tool_calls"] = new JsonArray(calls.Select(call => JsonNode.Parse(call)).ToArray());
        return envelope.ToJsonString();
    }

    private sealed class UnspecifiedSchemaFunction(string name = "Unspecified") : AIFunctionDeclaration
    {
        public override string Name => name;
        public override JsonElement JsonSchema => default;
    }

    private sealed class UnsupportedTool : AITool
    {
        public override string Name => "Unsupported";
    }

    private sealed class Context : IDisposable
    {
        private readonly RestClient client;
        private readonly HttpClient httpClient;

        public Context()
        {
            this.httpClient = new HttpClient(new TestHttpMessageHandler(async (request, token) =>
            {
                Assert.AreEqual(HttpMethod.Post, request.Method);
                Assert.AreEqual(new Uri("http://localhost/api/v1/chat/completions"), request.RequestUri);
                Assert.AreEqual("Bearer", request.Headers.Authorization?.Scheme);
                Assert.AreEqual("test-key", request.Headers.Authorization?.Parameter);
                Assert.AreEqual("application/json", request.Content!.Headers.ContentType?.MediaType);
                JsonObject payload = JsonNode.Parse(await request.Content.ReadAsStringAsync(token))!.AsObject();
                this.Payloads.Add(payload);
                return new HttpResponseMessage(this.Status)
                {
                    Content = new StringContent(this.Respond(this.Payloads.Count), null,
                        payload["stream"]!.GetValue<bool>() ? "text/event-stream" : "application/json")
                };
            }));
            this.client = new RestClient(new Uri("http://localhost/api/"), "test-key", this.httpClient);
            this.Model = new ChatCompletionModel("test-model", this.client);
            this.Model.InitializeModelProperties(new ModelPropsDto());
        }

        public ChatCompletionModel Model { get; }
        public List<JsonObject> Payloads { get; } = [];
        public Func<int, string> Respond { get; set; } = _ => TextResponse;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public void Dispose()
        {
            this.client.Dispose();
            this.httpClient.Dispose();
        }

        public JsonObject Build(IEnumerable<ChatMessage> messages, ChatOptions? options = null)
            => new ChatCompletionRequestBuilder(this.Model, messages, options, false).Build(ModelModalities.Text);
    }
}