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
[TestCategory("ChatReasoning")]
public sealed partial class ChatReasoningTests
{
    private const string Thoughts = "  Think carefully\nabout café 🌍. ";

    private const string TextResponse = """
                                        {"id":"chat-123","model":"server-model","created":1735689600,
                                         "choices":[{"index":0,"message":{"role":"assistant","content":"Done"},"finish_reason":"stop"}]}
                                        """;

    private const string ToolCall = """
                                    {"id":"call-original/ID","type":"function","function":{"name":"GetWeather","arguments":"{\"City\":\"café 🌍\"}"}}
                                    """;

    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [TestMethod]
    [DataRow(ReasoningEffort.None, "none")]
    [DataRow(ReasoningEffort.Low, "low")]
    [DataRow(ReasoningEffort.Medium, "medium")]
    [DataRow(ReasoningEffort.High, "high")]
    [DataRow(ReasoningEffort.ExtraHigh, "xhigh")]
    public void EveryEffortHasItsExactWireValueAndOverridesNativeEffort(ReasoningEffort effort, string expected)
    {
        using Context context = new();
        JsonObject raw = new() { ["reasoning_effort"] = "raw", ["reasoning_format"] = "none" };
        ChatOptions options = new()
        {
            RawRepresentationFactory = _ => raw,
            AdditionalProperties = new AdditionalPropertiesDictionary { ["reasoning_effort"] = "native" },
            Reasoning = new ReasoningOptions { Effort = effort }
        };

        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, "text")], options);

        AssertJson($$"""
                     {"model":"test-model","stream":false,"messages":[{"role":"user","content":"text"}],
                      "reasoning_effort":"{{expected}}","reasoning_format":"none"}
                     """, payload);
        Assert.AreEqual("raw", raw["reasoning_effort"]!.GetValue<string>());
        Assert.AreEqual("native", options.AdditionalProperties!["reasoning_effort"]);
        Assert.AreEqual(effort, options.Reasoning.Effort);
        Assert.AreEqual(0, context.Payloads.Count);
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("options")]
    [DataRow("empty-reasoning")]
    public void UnsetOptionsLeaveReasoningFieldsAndBudgetsUnset(string kind)
    {
        using Context context = new();
        ChatOptions? options = kind switch
        {
            "null" => null,
            "options" => new ChatOptions(),
            _ => new ChatOptions { Reasoning = new ReasoningOptions() }
        };

        AssertJson("""
                   {"model":"test-model","stream":false,"messages":[{"role":"user","content":"text"}]}
                   """, context.Build([new ChatMessage(ChatRole.User, "text")], options));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void UnsetTypedReasoningPreservesNativeSettingsAndIndependentSnapshots(bool emptyReasoning)
    {
        using Context context = new();
        JsonObject raw = new()
        {
            ["reasoning_effort"] = "raw-effort", ["reasoning_format"] = "raw-format", ["reasoning_budget_tokens"] = 23
        };
        JsonObject nativeBudget = new() { ["future"] = new JsonArray(1, 2) };
        ChatOptions options = new()
        {
            RawRepresentationFactory = _ => raw,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["reasoning_effort"] = "native-effort", ["reasoning_format"] = "none", ["future_reasoning"] = nativeBudget
            },
            Reasoning = emptyReasoning ? new ReasoningOptions() : null
        };
        JsonObject payload = context.Build([new ChatMessage(ChatRole.User, "text")], options);

        Assert.AreEqual("native-effort", payload["reasoning_effort"]!.GetValue<string>());
        Assert.AreEqual("none", payload["reasoning_format"]!.GetValue<string>());
        Assert.AreEqual(23, payload["reasoning_budget_tokens"]!.GetValue<int>());
        payload["future_reasoning"]!["future"]![0] = 99;
        payload["reasoning_budget_tokens"] = 99;
        Assert.AreEqual(1, nativeBudget["future"]![0]!.GetValue<int>());
        Assert.AreEqual(23, raw["reasoning_budget_tokens"]!.GetValue<int>());
        Assert.AreEqual("raw-format", raw["reasoning_format"]!.GetValue<string>());
        Assert.IsNull(options.Reasoning?.Effort);
        Assert.IsNull(options.Reasoning?.Output);
    }

    [TestMethod]
    [DataRow(ReasoningOutput.Full)]
    [DataRow(ReasoningOutput.None)]
    public void TypedOutputRequestsSeparateReasoningAndPreservesUnsetEffort(ReasoningOutput output)
    {
        using Context context = new();
        JsonObject raw = new() { ["reasoning_format"] = "raw-format", ["reasoning_effort"] = "native-effort" };
        ChatOptions options = new()
        {
            RawRepresentationFactory = _ => raw,
            AdditionalProperties = new AdditionalPropertiesDictionary { ["reasoning_format"] = "none" },
            Reasoning = new ReasoningOptions { Output = output }
        };

        AssertJson("""
                   {"model":"test-model","stream":false,"messages":[{"role":"user","content":"text"}],
                    "reasoning_effort":"native-effort","reasoning_format":"deepseek"}
                   """, context.Build([new ChatMessage(ChatRole.User, "text")], options));
        Assert.AreEqual("raw-format", raw["reasoning_format"]!.GetValue<string>());
        Assert.AreEqual("none", options.AdditionalProperties!["reasoning_format"]);
        Assert.AreEqual(output, options.Reasoning.Output);

        options.RawRepresentationFactory = null;
        options.AdditionalProperties = null;
        JsonObject withoutNative = context.Build([new ChatMessage(ChatRole.User, "text")], options);
        Assert.AreEqual("deepseek", withoutNative["reasoning_format"]!.GetValue<string>());
        Assert.IsFalse(withoutNative.ContainsKey("reasoning_effort"));
        Assert.IsFalse(withoutNative.ContainsKey("reasoning_budget_tokens"));
    }

    [TestMethod]
    [DataRow(ReasoningOutput.Full)]
    [DataRow(ReasoningOutput.None)]
    public void ReasoningPreferencesAreSnapshottedAndReusableByBothResponseReaders(ReasoningOutput output)
    {
        using Context context = new();
        ChatOptions options = new() { Reasoning = new ReasoningOptions { Output = output, Effort = ReasoningEffort.ExtraHigh } };
        ChatCompletionRequestBuilder builder = new(context.Model, [new ChatMessage(ChatRole.User, "text")], options, true);
        JsonObject first = builder.Build(ModelModalities.Text);
        string original = first.ToJsonString();
        Assert.AreEqual(output, builder.ConversionContext.ReasoningOutput);
        options.Reasoning.Output = ReasoningOutput.Summary;
        options.Reasoning.Effort = ReasoningEffort.None;
        first["reasoning_format"] = "none";
        first["reasoning_effort"] = "low";

        AssertJson(original, builder.Build(ModelModalities.Text));
        Assert.AreEqual(output, builder.ConversionContext.ReasoningOutput);
        using JsonDocument response = JsonDocument.Parse(Response(null));
        ChatResponse converted = ChatCompletionResponseReader.Read(response.RootElement, builder.ConversionContext);
        Assert.AreEqual(output == ReasoningOutput.Full ? 1 : 0, converted.Messages[0].Contents.OfType<TextReasoningContent>().Count());
        Assert.IsTrue(builder.Build(ModelModalities.Text)["stream_options"]!["include_usage"]!.GetValue<bool>());
    }

    [TestMethod]
    [DataRow("summary")]
    [DataRow("unknown-output")]
    [DataRow("unknown-effort")]
    public void UnsupportedReasoningOptionsFailExplicitlyBeforeSending(string kind)
    {
        using Context context = new();
        ChatOptions options = new()
        {
            Reasoning = kind switch
            {
                "summary" => new ReasoningOptions { Output = ReasoningOutput.Summary },
                "unknown-output" => new ReasoningOptions { Output = (ReasoningOutput)99 },
                _ => new ReasoningOptions { Effort = (ReasoningEffort)99 }
            },
            AdditionalProperties = new AdditionalPropertiesDictionary { ["reasoning_format"] = "deepseek" }
        };

        NotSupportedException error = Assert.ThrowsExactly<NotSupportedException>(() => context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "text")], options));

        if (kind == "summary")
        {
            StringAssert.Contains(error.Message, "summaries");
        }

        Assert.AreEqual(0, context.Payloads.Count);
        Assert.AreEqual("deepseek", options.AdditionalProperties!["reasoning_format"]);
    }

    [TestMethod]
    public async Task UnsupportedTemplateEffortRetainsHttp400ExplanationWithoutDowngradingOrRetrying()
    {
        using Context context = new();
        context.Model.InitializeModelProperties(new ModelPropsDto
        {
            ChatTemplateCaps = new ChatTemplateCapabilitiesDto { SupportsReasoningEffort = true, ReasoningEffortLevels = ["low"], ReasoningEffortRejected = ["xhigh"] }
        });
        context.Status = HttpStatusCode.BadRequest;
        context.Respond = _ => """
                               {"error":{"code":400,"type":"invalid_request_error","message":"reasoning_effort xhigh is not supported by this chat template; supported levels: low"}}
                               """;

        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => context.Model.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "text")], new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh } }).WaitAsync(Watchdog));

        Assert.AreEqual(HttpStatusCode.BadRequest, error.StatusCode);
        StringAssert.Contains(error.Message, "reasoning_effort xhigh is not supported by this chat template; supported levels: low");
        Assert.HasCount(1, context.Payloads);
        Assert.AreEqual("xhigh", context.Payloads[0]["reasoning_effort"]!.GetValue<string>());
        Assert.IsFalse(context.Payloads[0].ContainsKey("reasoning_budget_tokens"));
        context.Status = HttpStatusCode.OK;
        context.Respond = _ => TextResponse;
        Assert.AreEqual("Done", (await context.Model.GetResponseAsync([new ChatMessage(ChatRole.User, "next")]).WaitAsync(Watchdog)).Text);
    }

    private static string Response(string? text, string? reasoning = Thoughts, params string[] calls)
    {
        JsonObject envelope = JsonNode.Parse(TextResponse)!.AsObject();
        JsonNode message = envelope["choices"]![0]!["message"]!;
        message["content"] = text;
        message["reasoning_content"] = reasoning;
        if (calls.Length != 0)
        {
            message["tool_calls"] = new JsonArray(calls.Select(call => JsonNode.Parse(call)).ToArray());
            envelope["choices"]![0]!["finish_reason"] = "tool_calls";
        }

        return envelope.ToJsonString();
    }

    private static ReasoningOutput? Output(string mode) => mode switch
    {
        "unset" => null,
        "full" => ReasoningOutput.Full,
        "none" => ReasoningOutput.None,
        _ => throw new AssertFailedException("Unsupported test output mode.")
    };

    private static void AssertJson(string expected, JsonNode actual)
        => Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"Unexpected JSON: {actual.ToJsonString()}");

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
                this.Payloads.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject());
                return new HttpResponseMessage(this.Status) { Content = new StringContent(this.Respond(this.Payloads.Count)) };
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