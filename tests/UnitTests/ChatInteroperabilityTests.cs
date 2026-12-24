using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLamaServerClient;
using LLamaServerClient.Chat;
using LLamaServerClient.DTO;
using LLamaServerClient.Transport;
using Microsoft.Extensions.AI;

namespace UnitTests;

[TestClass]
[TestCategory("ChatInteroperability")]
public sealed class ChatInteroperabilityTests
{
    private const string Arguments = """{"City":"café 🌍","days":2}""";
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FunctionInvocationMiddlewarePerformsExactlyOneInvocationAndTwoRequests(bool streaming)
    {
        using Context context = new(streaming, Arguments);
        int invocations = 0;
        AIFunction function = AIFunctionFactory.Create((string City, int days) =>
        {
            Assert.AreEqual("café 🌍", City);
            Assert.AreEqual(2, days);
            Interlocked.Increment(ref invocations);
            return new Dictionary<string, object?> { ["TemperatureC"] = 21, ["City"] = City };
        }, "GetWeather", "Get the weather.");
        using IChatClient pipeline = CreatePipeline(context.Model);
        List<ChatMessage> messages = [new(ChatRole.User, "weather")];
        ChatOptions options = Options(function);

        ChatResponse response = await InferAsync(pipeline, messages, options, streaming).WaitAsync(Watchdog);

        Assert.AreEqual(1, invocations);
        Assert.AreEqual("Done", response.Text);
        Assert.AreEqual(ChatFinishReason.Stop, response.FinishReason);
        Assert.AreEqual("chat-2", response.ResponseId);
        Assert.AreEqual("server-model", response.ModelId);
        Assert.AreEqual(24L, response.Usage!.TotalTokenCount);
        Assert.HasCount(2, context.Payloads);
        AssertPayloadOptions(context.Payloads[0], streaming);
        AssertPayloadOptions(context.Payloads[1], streaming);
        Assert.AreEqual("GetWeather", context.Payloads[0].GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.HasCount(1, context.Payloads[0].GetProperty("messages").EnumerateArray().ToArray());
        JsonElement history = context.Payloads[1].GetProperty("messages");
        Assert.AreEqual(3, history.GetArrayLength());
        Assert.AreEqual("user", history[0].GetProperty("role").GetString());
        Assert.AreEqual("weather", history[0].GetProperty("content").GetString());
        Assert.AreEqual("assistant", history[1].GetProperty("role").GetString());
        JsonElement call = history[1].GetProperty("tool_calls")[0];
        Assert.AreEqual("original-call-ID", call.GetProperty("id").GetString());
        Assert.AreEqual("function", call.GetProperty("type").GetString());
        Assert.AreEqual("GetWeather", call.GetProperty("function").GetProperty("name").GetString());
        AssertJson(Arguments, JsonSerializer.Deserialize<JsonElement>(call.GetProperty("function").GetProperty("arguments").GetString()!));
        Assert.AreEqual("tool", history[2].GetProperty("role").GetString());
        Assert.AreEqual("original-call-ID", history[2].GetProperty("tool_call_id").GetString());
        AssertJson("""{"TemperatureC":21,"City":"café 🌍"}""", JsonSerializer.Deserialize<JsonElement>(history[2].GetProperty("content").GetString()!));
        Assert.IsTrue(context.Streams.All(stream => stream.Disposed));
        Assert.HasCount(1, messages);
        Assert.AreSame(function, options.Tools![0]);
        Assert.AreEqual(ChatToolMode.Auto, options.ToolMode);
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow(false, "invocation")]
    [DataRow(true, "invocation")]
    [DataRow(false, "missing")]
    [DataRow(true, "missing")]
    [DataRow(false, "type")]
    [DataRow(true, "type")]
    [DataRow(false, "malformed")]
    [DataRow(true, "malformed")]
    public async Task InvocationAndArgumentFailuresSendOneMatchingErrorResultAndTerminate(bool streaming, string failure)
    {
        string arguments = failure switch
        {
            "missing" => "{}", "type" => """{"City":"café 🌍","days":"invalid"}""",
            "malformed" => """{"City":"café 🌍","days": """, _ => Arguments
        };
        using Context context = new(streaming, arguments);
        int invocations = 0;

        string GetWeather(string City, int days)
        {
            Interlocked.Increment(ref invocations);
            throw new InvalidOperationException("controlled invocation failure");
        }

        AIFunction function = AIFunctionFactory.Create(GetWeather, "GetWeather");
        using IChatClient pipeline = CreatePipeline(context.Model);

        ChatResponse response = await InferAsync(pipeline, [new ChatMessage(ChatRole.User, "weather")], Options(function), streaming).WaitAsync(Watchdog);

        Assert.AreEqual(failure == "invocation" ? 1 : 0, invocations);
        Assert.AreEqual("Done", response.Text);
        Assert.HasCount(2, context.Payloads);
        JsonElement history = context.Payloads[1].GetProperty("messages");
        Assert.AreEqual(3, history.GetArrayLength());
        Assert.AreEqual("original-call-ID", history[1].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.AreEqual("tool", history[2].GetProperty("role").GetString());
        Assert.AreEqual("original-call-ID", history[2].GetProperty("tool_call_id").GetString());
        Assert.AreEqual("Error: Function failed.", history[2].GetProperty("content").GetString());
        Assert.IsTrue(context.Streams.All(stream => stream.Disposed));
        await context.AssertGateAvailableAsync();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MiddlewarePreservesServiceDiscoveryAndDisposalLeavesModelAndNativeJsonUsable(bool streaming)
    {
        using Context context = new(streaming, Arguments);
        IChatClient pipeline = CreatePipeline(context.Model);
        Assert.AreSame(context.Model, pipeline.GetService(typeof(ChatCompletionModel)));
        Assert.AreSame(context.Model, pipeline.GetService(typeof(Model)));
        ChatClientMetadata metadata = (ChatClientMetadata)pipeline.GetService(typeof(ChatClientMetadata))!;
        Assert.AreEqual("llamacpp", metadata.ProviderName);
        Assert.AreEqual(new Uri("http://localhost/api/"), metadata.ProviderUri);
        Assert.AreEqual("test-model", metadata.DefaultModelId);
        Assert.IsNull(pipeline.GetService(typeof(string)));
        Assert.IsNull(pipeline.GetService(typeof(ChatCompletionModel), "key"));
        Assert.IsNull(pipeline.GetService(typeof(ChatClientMetadata), "key"));
        pipeline.Dispose();
        pipeline.Dispose();
        context.Model.Dispose();
        ChatOptions options = Options(AIFunctionFactory.Create(() => "result", "GetWeather"));

        ChatResponse response = await InferAsync(context.Model, [new ChatMessage(ChatRole.User, "weather")], options, streaming).WaitAsync(Watchdog);

        Assert.HasCount(1, context.Payloads);
        AssertPayloadOptions(context.Payloads[0], streaming);
        FunctionCallContent call = response.Messages[0].Contents.OfType<FunctionCallContent>().Single();
        Assert.AreEqual("original-call-ID", call.CallId);
        Assert.IsNull(call.Exception);
        Assert.AreSame(context.Model, context.Model.GetService(typeof(IChatClient)));
        await context.AssertGateAvailableAsync();
    }

    private static IChatClient CreatePipeline(ChatCompletionModel model)
        => new ChatClientBuilder(model).UseFunctionInvocation(configure: client =>
        {
            client.MaximumIterationsPerRequest = 2;
            client.MaximumConsecutiveErrorsPerRequest = 2;
            client.IncludeDetailedErrors = false;
        }).Build();

    private static ChatOptions Options(AIFunction function)
        => new()
        {
            Tools = [function], ToolMode = ChatToolMode.Auto,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["response_format"] = JsonNode.Parse("""{"type":"json_schema","json_schema":{"name":"NativeResult","schema":{"type":"object","properties":{"Original":{"type":"string"}}}}}"""),
                ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false }
            }
        };

    private static Task<ChatResponse> InferAsync(IChatClient client, IEnumerable<ChatMessage> messages, ChatOptions options, bool streaming)
        => streaming ? client.GetStreamingResponseAsync(messages, options).ToChatResponseAsync() : client.GetResponseAsync(messages, options);

    private static void AssertJson(string expected, JsonElement actual)
        => Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(expected), actual), $"Unexpected JSON: {actual}");

    private static void AssertPayloadOptions(JsonElement payload, bool streaming)
    {
        Assert.AreEqual("test-model", payload.GetProperty("model").GetString());
        Assert.AreEqual(streaming, payload.GetProperty("stream").GetBoolean());
        AssertJson("""{"type":"json_schema","json_schema":{"name":"NativeResult","schema":{"type":"object","properties":{"Original":{"type":"string"}}}}}""", payload.GetProperty("response_format"));
        AssertJson("""{"enable_thinking":false}""", payload.GetProperty("chat_template_kwargs"));
        if (streaming)
        {
            Assert.IsTrue(payload.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        }
    }

    private sealed class Context : IDisposable
    {
        private readonly RestClient client;
        private readonly HttpClient httpClient;
        private readonly CancellationTokenSource lifetime = new(Watchdog);
        private int requestCount;

        public Context(bool streaming, string arguments)
        {
            this.httpClient = new HttpClient(new TestHttpMessageHandler(async (request, token) =>
            {
                Assert.AreEqual(HttpMethod.Post, request.Method);
                Assert.AreEqual("/api/v1/chat/completions", request.RequestUri!.AbsolutePath);
                int number = Interlocked.Increment(ref this.requestCount);
                Assert.IsTrue(number <= 2, "The controlled conversation permits only two HTTP requests.");
                this.Payloads.Add(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token)));
                if (!streaming)
                {
                    string body = $$$"""
                                     {"id":"chat-{{{number}}}","model":"server-model","created":1735689600,
                                      "choices":[{"index":0,"message":{{{(number == 1 ? ToolMessage(arguments) : "{\"role\":\"assistant\",\"content\":\"Done\"}")}}},
                                      "finish_reason":"{{{(number == 1 ? "tool_calls" : "stop")}}}"}],
                                      "usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12}}
                                     """;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
                }

                ControlledEventStream stream = new() { MaximumReadSize = 3 };
                this.Streams.Add(stream);
                stream.Publish(StreamChunk(number, """{"role":"assistant","content":null}"""));
                if (number == 1)
                {
                    int split = arguments.Length / 2;
                    stream.Publish(StreamChunk(number, JsonSerializer.Serialize(new
                    {
                        tool_calls = new[] { new { index = 0, id = "original-call-ID", type = "function", function = new { name = "GetWeather", arguments = arguments[..split] } } }
                    })));
                    stream.Publish(StreamChunk(number, JsonSerializer.Serialize(new
                    {
                        tool_calls = new[] { new { index = 0, function = new { arguments = arguments[split..] } } }
                    })));
                }
                else
                {
                    stream.Publish(StreamChunk(number, """{"content":"Done"}"""));
                }

                stream.Publish(StreamChunk(number, "{}", number == 1 ? "tool_calls" : "stop"));
                stream.Publish($$$"""
                                  {"id":"chat-{{{number}}}","model":"server-model","created":1735689601,"choices":[],
                                   "usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12}}
                                  """);
                stream.Publish("[DONE]");
                StreamContent content = new(stream);
                content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }));
            this.client = new RestClient(new Uri("http://localhost/api/"), "test-key", this.httpClient);
            this.Model = new ChatCompletionModel("test-model", this.client, this.lifetime.Token);
            this.Model.InitializeModelProperties(new ModelPropsDto());
        }

        public ChatCompletionModel Model { get; }
        public List<JsonElement> Payloads { get; } = [];
        public List<ControlledEventStream> Streams { get; } = [];

        public void Dispose()
        {
            this.lifetime.Cancel();
            this.lifetime.Dispose();
            this.client.Dispose();
            this.httpClient.Dispose();
            foreach (ControlledEventStream stream in this.Streams)
            {
                stream.Dispose();
            }
        }

        public Task AssertGateAvailableAsync()
            => this.Model.RunRequestAsync((_, _, _) => Task.FromResult(1), default).WaitAsync(Watchdog);

        private static string ToolMessage(string arguments)
            => JsonSerializer.Serialize(new
            {
                role = "assistant", content = (string?)null,
                tool_calls = new[] { new { id = "original-call-ID", type = "function", function = new { name = "GetWeather", arguments } } }
            });

        private static string StreamChunk(int number, string delta, string? finish = null)
            => $$"""
                 {"id":"chat-{{number}}","model":"server-model","created":1735689600,
                  "choices":[{"index":0,"delta":{{delta}},"finish_reason":{{JsonSerializer.Serialize(finish)}}}]}
                 """;
    }
}