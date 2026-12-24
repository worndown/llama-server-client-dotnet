using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLamaServerClient.Chat;
using LLamaServerClient.DTO;
using LLamaServerClient.Transport;
using Microsoft.Extensions.AI;

namespace UnitTests;

[TestClass]
[TestCategory("ChatStreamingTools")]
public sealed partial class ChatStreamingToolsTests
{
    private const string Initial = """
                                   {"id":"chat-tools","model":"server-model","created":1735689600,
                                    "choices":[{"index":0,"delta":{"role":"assistant","content":null},"finish_reason":null}]}
                                   """;

    private const string Usage = """
                                 {"id":"chat-tools","model":"server-model","created":1735689610,"choices":[],
                                  "usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12,"prompt_tokens_details":{"cached_tokens":7}},
                                  "timings":{"predicted_n":2},"system_fingerprint":"fingerprint"}
                                 """;

    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(3, false)]
    [DataRow(int.MaxValue, false)]
    [DataRow(1, true)]
    [DataRow(3, true)]
    [DataRow(int.MaxValue, true)]
    public async Task SplitSyntaxAndStringsEmitOneCompleteCallAtFinishAndAggregateWithUsage(int maximumReadSize, bool mixed)
    {
        using Context context = new();
        context.Stream.MaximumReadSize = maximumReadSize;
        context.Stream.Publish(Initial);
        if (mixed)
        {
            context.Stream.Publish(Chunk("""{"reasoning_content":"Think "}"""));
            context.Stream.Publish(Chunk("""{"content":"Checking "}"""));
        }

        string[] fragments = ["{", "\"City\":\"ca", "fé 🌍\",\"escaped\":\"a\\", "\"b\",\"nested\":{\"values\":[null,tr", "ue,3]}}"];
        List<string> deltas = [];
        for (int i = 0; i < fragments.Length; i++)
        {
            string delta = ToolDelta(Tool(fragments[i], 5, i == 0 ? "call-original" : null, i == 0 ? "GetWeather" : null, i == 0));
            deltas.Add(delta);
            context.Stream.Publish(Chunk(delta));
        }

        if (mixed)
        {
            context.Stream.Publish(Chunk("""{"reasoning_content":"carefully.","content":"now."}"""));
        }

        context.Stream.Publish(Chunk(finish: "tool_calls"));
        context.Stream.Publish(Usage);
        context.Stream.Publish("""{"id":"chat-tools","model":"server-model","created":1735689611,"choices":[],"future":{"value":4}}""");
        context.Stream.Publish("[DONE]");
        List<ChatResponseUpdate> updates = [];

        ChatResponse response = await RecordAsync(context.Responses(), updates).ToChatResponseAsync().WaitAsync(Watchdog);
        context.Dispose();

        Assert.HasCount(1, response.Messages);
        Assert.AreEqual(ChatRole.Assistant, response.Messages[0].Role);
        Assert.AreEqual("chat-tools", response.ResponseId);
        Assert.AreEqual("server-model", response.ModelId);
        Assert.AreEqual("chat-tools", response.Messages[0].MessageId);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1735689600), response.CreatedAt);
        Assert.AreEqual(ChatFinishReason.ToolCalls, response.FinishReason);
        Assert.AreEqual(mixed ? "Checking now." : "", response.Text);
        Assert.HasCount(mixed ? 2 : 0, response.Messages[0].Contents.OfType<TextReasoningContent>().ToArray());
        if (mixed)
        {
            Assert.AreEqual("Think carefully.", string.Concat(response.Messages[0].Contents.OfType<TextReasoningContent>().Select(content => content.Text)));
        }

        Assert.AreEqual(10L, response.Usage!.InputTokenCount);
        Assert.AreEqual(2L, response.Usage.OutputTokenCount);
        Assert.AreEqual(12L, response.Usage.TotalTokenCount);
        Assert.AreEqual(7L, response.Usage.CachedInputTokenCount);
        Assert.AreEqual(2, ((JsonElement)response.AdditionalProperties!["timings"]!).GetProperty("predicted_n").GetInt32());
        Assert.AreEqual(4, ((JsonElement)response.AdditionalProperties["future"]!).GetProperty("value").GetInt32());
        Assert.IsFalse(response.Messages[0].AdditionalProperties!.ContainsKey("timings"));

        ChatResponseUpdate finish = updates.Single(update => update.FinishReason is not null);
        FunctionCallContent call = (FunctionCallContent)finish.Contents.Single();
        Assert.AreSame(call, response.Messages[0].Contents.OfType<FunctionCallContent>().Single());
        Assert.AreEqual("call-original", call.CallId);
        Assert.AreEqual("GetWeather", call.Name);
        Assert.IsNull(call.Exception);
        Assert.AreEqual("café 🌍", ((JsonElement)call.Arguments!["City"]!).GetString());
        Assert.AreEqual("a\"b", ((JsonElement)call.Arguments["escaped"]!).GetString());
        Assert.AreEqual(3, ((JsonElement)call.Arguments["nested"]!).GetProperty("values")[2].GetInt32());
        Assert.AreEqual(string.Concat(fragments), ((JsonElement)call.RawRepresentation!).GetProperty("function").GetProperty("arguments").GetString());
        Assert.AreEqual(5, ((JsonElement)call.RawRepresentation!).GetProperty("index").GetInt32());
        Assert.IsTrue(updates.Where(update => update != finish).All(update => update.Contents.All(content => content is not FunctionCallContent)));
        ChatResponseUpdate[] partials = updates.Where(update => update.AdditionalProperties?.ContainsKey("tool_calls") == true).ToArray();
        Assert.HasCount(fragments.Length, partials);
        for (int i = 0; i < partials.Length; i++)
        {
            Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(deltas[i]),
                ((JsonElement)partials[i].RawRepresentation!).GetProperty("choices")[0].GetProperty("delta")));
            Assert.AreEqual(fragments[i], ((JsonElement)partials[i].AdditionalProperties!["tool_calls"]!)[0].GetProperty("function").GetProperty("arguments").GetString());
        }

        ChatResponseUpdate usage = updates.Single(update => update.Contents.Any(content => content is UsageContent));
        Assert.IsNull(usage.MessageId);
        Assert.IsNull(usage.Role);
        Assert.IsNull(usage.FinishReason);
        Assert.IsTrue(context.Stream.Disposed);
        Assert.IsTrue(context.Contents[0].Disposed);
        Assert.AreEqual(1, context.RequestCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InterleavedSparseIndicesAcceptLateAndRepeatedIdentityAndFinishWithSortedCalls(bool argumentsAtFinish)
    {
        using Context context = new();
        context.Stream.Publish(Initial);
        context.Stream.Publish(Chunk(ToolDelta(Tool("{\"second\":\"a", 8, "second-id", "Second", true), Tool("{\"first\":", 2))));
        context.Stream.Publish(Chunk(ToolDelta(new JsonObject { ["index"] = 2, ["id"] = "first-id", ["type"] = "function" })));
        context.Stream.Publish(Chunk(ToolDelta(Tool("", 8, "second-id", "Second", true), Tool("true", 2, name: "First"))));
        string finalDelta = ToolDelta(Tool("b\"}", 8), Tool("}", 2));
        if (!argumentsAtFinish)
        {
            context.Stream.Publish(Chunk(finalDelta));
        }

        context.Stream.Publish(Chunk(argumentsAtFinish ? finalDelta : "{}", "tool_calls"));
        context.Stream.Publish(Usage);
        context.Stream.Publish("[DONE]");
        List<ChatResponseUpdate> updates = [];

        ChatResponse response = await RecordAsync(context.Responses(), updates).ToChatResponseAsync().WaitAsync(Watchdog);

        Assert.HasCount(1, response.Messages);
        FunctionCallContent[] calls = response.Messages[0].Contents.OfType<FunctionCallContent>().ToArray();
        Assert.HasCount(2, calls);
        Assert.AreEqual("first-id", calls[0].CallId);
        Assert.AreEqual("First", calls[0].Name);
        Assert.IsTrue(((JsonElement)calls[0].Arguments!["first"]!).GetBoolean());
        Assert.AreEqual("second-id", calls[1].CallId);
        Assert.AreEqual("Second", calls[1].Name);
        Assert.AreEqual("ab", ((JsonElement)calls[1].Arguments!["second"]!).GetString());
        Assert.IsTrue(calls.All(call => call.Exception is null));
        Assert.HasCount(2, updates.Single(update => update.FinishReason is not null).Contents);
        Assert.IsTrue(updates.Where(update => update.FinishReason is null).All(update => update.Contents.All(content => content is not FunctionCallContent)));
        await context.AssertGateAvailableAsync();
    }

    private static string Chunk(string delta = "{}", string? finish = null)
        => $$"""
             {"id":"chat-tools","model":"server-model","created":1735689600,
              "choices":[{"index":0,"delta":{{delta}},"finish_reason":{{JsonSerializer.Serialize(finish)}}}]}
             """;

    private static JsonObject Tool(string? arguments, int index = 0, string? id = null, string? name = null, bool type = false)
    {
        JsonObject tool = new() { ["index"] = index };
        if (id is not null)
        {
            tool["id"] = id;
        }

        if (type)
        {
            tool["type"] = "function";
        }

        JsonObject function = new();
        if (name is not null)
        {
            function["name"] = name;
        }

        if (arguments is not null)
        {
            function["arguments"] = arguments;
        }

        tool["function"] = function;
        return tool;
    }

    private static string ToolDelta(params JsonObject[] tools)
        => new JsonObject { ["tool_calls"] = new JsonArray(tools) }.ToJsonString();

    private static async IAsyncEnumerable<ChatResponseUpdate> RecordAsync(IAsyncEnumerable<ChatResponseUpdate> source, List<ChatResponseUpdate> updates)
    {
        await foreach (ChatResponseUpdate update in source)
        {
            updates.Add(update);
            yield return update;
        }
    }

    private static async Task<List<ChatResponseUpdate>> CollectAsync(IAsyncEnumerable<ChatResponseUpdate> source)
    {
        List<ChatResponseUpdate> updates = [];
        await foreach (ChatResponseUpdate update in source)
        {
            updates.Add(update);
        }

        return updates;
    }

    private sealed class TrackedContent(Stream stream) : StreamContent(stream)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            this.Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class Context : IDisposable
    {
        private readonly RestClient client;
        private readonly HttpClient httpClient;
        private readonly CancellationTokenSource lifetime = new(Watchdog);
        private bool disposed;
        private int requestCount;

        public Context()
        {
            this.AddStream();
            this.httpClient = new HttpClient(new TestHttpMessageHandler((request, _) =>
            {
                Assert.AreEqual(HttpMethod.Post, request.Method);
                Assert.AreEqual("/v1/chat/completions", request.RequestUri!.AbsolutePath);
                int index = Interlocked.Increment(ref this.requestCount) - 1;
                Assert.IsTrue(index < this.Contents.Count, "Unexpected stream replay or extra request.");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = this.Contents[index] });
            }));
            this.client = new RestClient(new Uri("http://localhost/"), "test-key", this.httpClient);
            this.Model = new ChatCompletionModel("test-model", this.client, this.lifetime.Token);
            this.Model.InitializeModelProperties(new ModelPropsDto());
        }

        public ChatCompletionModel Model { get; }
        public List<ControlledEventStream> Streams { get; } = [];
        public List<TrackedContent> Contents { get; } = [];
        public ControlledEventStream Stream => this.Streams[0];
        public int RequestCount => Volatile.Read(ref this.requestCount);

        public void Dispose()
        {
            if (this.disposed)
            {
                return;
            }

            this.disposed = true;
            this.lifetime.Cancel();
            this.lifetime.Dispose();
            this.client.Dispose();
            this.httpClient.Dispose();
            foreach (TrackedContent content in this.Contents)
            {
                content.Dispose();
            }
        }

        public ControlledEventStream AddStream()
        {
            ControlledEventStream stream = new();
            TrackedContent content = new(stream);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            this.Streams.Add(stream);
            this.Contents.Add(content);
            return stream;
        }

        public IAsyncEnumerable<ChatResponseUpdate> Responses(CancellationToken cancellationToken = default)
            => this.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "tools")], cancellationToken: cancellationToken);

        public Task AssertGateAvailableAsync()
            => this.Model.RunRequestAsync((_, _, _) => Task.FromResult(1), default).WaitAsync(Watchdog);
    }
}