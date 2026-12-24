using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using LLamaServerClient.Chat;
using LLamaServerClient.DTO;
using LLamaServerClient.Transport;
using Microsoft.Extensions.AI;

namespace UnitTests;

[TestClass]
[TestCategory("ChatSseResponses")]
public sealed partial class ChatSseResponsesTests
{
    private const string Initial = """
                                   {"id":"chat-123","model":"server-model","created":1735689600,"object":"chat.completion.chunk",
                                    "choices":[{"index":0,"delta":{"role":"assistant","content":null},"finish_reason":null}]}
                                   """;

    private const string Usage = """
                                 {"id":"chat-123","model":"server-model","created":1735689610,"choices":[],
                                  "usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12,"prompt_tokens_details":{"cached_tokens":7}},
                                  "timings":{"prompt_n":10,"nested":[{"value":2}]},"system_fingerprint":"fingerprint","future":{"array":[null,true,3]}}
                                 """;

    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [TestMethod]
    [DataRow("\n")]
    [DataRow("\r\n")]
    public async Task JsonTextPreservesUnicodeEscapesAndWhitespace(string lineEnding)
    {
        using Context context = new();
        context.Stream.MaximumReadSize = 1;
        string literal = "café 🌍 \"cedar\" \\ path\n  spaced\t終わり".Replace("\n", lineEnding, StringComparison.Ordinal);
        string content = """{"value":"café 🌍 \"cedar\" \\ path\n  spaced\t終わり"}""";
        if (lineEnding == "\r\n")
        {
            content = content.Replace("\\n", "\\r\\n", StringComparison.Ordinal);
        }

        int split = content.IndexOf(@"\\ path", StringComparison.Ordinal) + 1;
        context.Stream.Publish(Initial);
        context.Stream.Publish(Chunk(JsonSerializer.Serialize(new { content = content[..split] })));
        context.Stream.Publish(Chunk(JsonSerializer.Serialize(new { content = content[split..] })));
        context.Stream.Publish(Chunk(finish: "stop"));
        context.Stream.Publish(Usage);
        context.Stream.Publish("[DONE]");

        ChatResponse response = await context.Model.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, literal)], new ChatOptions { ResponseFormat = ChatResponseFormat.Json })
            .ToChatResponseAsync().WaitAsync(Watchdog);

        Assert.AreEqual(literal, context.Payload.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.AreEqual("json_object", context.Payload.GetProperty("response_format").GetProperty("type").GetString());
        Assert.AreEqual(content, response.Text);
        using JsonDocument json = JsonDocument.Parse(response.Text);
        Assert.AreEqual(literal, json.RootElement.GetProperty("value").GetString());
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(int.MaxValue)]
    public async Task FragmentedMultilineEventsAggregateTextReasoningIdentityUsageAndMetadata(int maximumReadSize)
    {
        using Context context = new("folder/model with spaces&model=other#fragment");
        context.Stream.MaximumReadSize = maximumReadSize;
        context.Stream.PublishRaw(": ping\r\n\r\nevent: message\r\ndata:\r\n\r\n");
        context.Stream.Publish(Initial);
        context.Stream.Publish(Chunk("""{"reasoning_content":"Think "}""", created: 1735689601));
        context.Stream.Publish(Chunk("""{"reasoning_content":"about café 🌍."}""", created: 1735689602));
        context.Stream.Publish(Chunk("""{"content":"Hello, "}""", created: 1735689603));
        context.Stream.Publish(Chunk("""{"content":"café 🌍!","message_extra":{"values":[4]}}""", created: 1735689604,
            choiceMetadata: """ "logprobs":{"content":[{"token":"answer","logprob":-0.5}]},"choice_extra":[1,2] """));
        context.Stream.Publish(Chunk(finish: "stop", created: 1735689605));
        context.Stream.Publish(Usage);
        context.Stream.Publish("[DONE]");

        // The protocol sentinel ends enumeration even when the transport remains open.
        List<ChatResponseUpdate> updates = [];
        ChatResponse response = await RecordAsync(context.Model.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "  Hello\n") { AuthorName = "user" }],
                new ChatOptions { Instructions = "Be brief", Temperature = 0.25f, MaxOutputTokens = 12 }), updates)
            .ToChatResponseAsync().WaitAsync(Watchdog);

        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>($$"""
                                                                                       {"model":{{JsonSerializer.Serialize(context.Model.Id)}},"stream":true,"temperature":0.25,"max_completion_tokens":12,
                                                                                        "stream_options":{"include_usage":true},
                                                                                        "messages":[{"role":"system","content":"Be brief"},{"role":"user","name":"user","content":"  Hello\n"}]}
                                                                                       """), context.Payload));
        Assert.AreEqual(1, context.RequestCount);
        Assert.AreEqual("chat-123", response.ResponseId);
        Assert.AreEqual("server-model", response.ModelId);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1735689600), response.CreatedAt);
        Assert.AreEqual(ChatFinishReason.Stop, response.FinishReason);
        Assert.AreEqual("Hello, café 🌍!", response.Text);
        Assert.HasCount(1, response.Messages);
        ChatMessage message = response.Messages[0];
        Assert.AreEqual(ChatRole.Assistant, message.Role);
        Assert.AreEqual(response.ResponseId, message.MessageId);
        Assert.AreEqual(response.CreatedAt, message.CreatedAt);
        Assert.HasCount(2, message.Contents);
        Assert.AreEqual("Think about café 🌍.", ((TextReasoningContent)message.Contents[0]).Text);
        Assert.AreEqual(10L, response.Usage!.InputTokenCount);
        Assert.AreEqual(2L, response.Usage.OutputTokenCount);
        Assert.AreEqual(12L, response.Usage.TotalTokenCount);
        Assert.AreEqual(7L, response.Usage.CachedInputTokenCount);
        Assert.IsNull(response.Usage.ReasoningTokenCount);
        Assert.AreEqual(2, ((JsonElement)response.AdditionalProperties!["timings"]!).GetProperty("nested")[0].GetProperty("value").GetInt32());
        Assert.AreEqual("fingerprint", ((JsonElement)response.AdditionalProperties["system_fingerprint"]!).GetString());
        Assert.AreEqual(4, ((JsonElement)message.AdditionalProperties!["message_extra"]!).GetProperty("values")[0].GetInt32());
        Assert.AreEqual(-0.5, ((JsonElement)message.AdditionalProperties["logprobs"]!).GetProperty("content")[0].GetProperty("logprob").GetDouble());
        Assert.IsFalse(message.AdditionalProperties.ContainsKey("timings"));
        Assert.IsFalse(response.AdditionalProperties.ContainsKey("logprobs"));
        Assert.IsTrue(updates.All(update => update.ResponseId == "chat-123" && update.ModelId == "server-model"));
        Assert.IsTrue(updates.Where(update => update.MessageId is not null).All(update => update.MessageId == "chat-123"));
        Assert.HasCount(0, updates[0].Contents);
        Assert.AreEqual(ChatRole.Assistant, updates[0].Role);
        ChatResponseUpdate finish = updates.Single(update => update.FinishReason is not null);
        Assert.HasCount(0, finish.Contents);
        ChatResponseUpdate usage = updates.Single(update => update.Contents.Any(content => content is UsageContent));
        Assert.IsNull(usage.MessageId);
        Assert.IsNull(usage.Role);
        Assert.IsNull(usage.FinishReason);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1735689610), usage.CreatedAt);
        Assert.IsTrue(context.Stream.Disposed);
        Assert.IsTrue(context.Content.Disposed);
        await context.AssertGateAvailableAsync();
        context.Dispose();
        foreach (ChatResponseUpdate update in updates)
        {
            Assert.AreEqual("chat-123", ((JsonElement)update.RawRepresentation!).GetProperty("id").GetString());
        }

        Assert.AreEqual(JsonValueKind.Null, ((JsonElement)usage.AdditionalProperties!["future"]!).GetProperty("array")[0].ValueKind);
        Assert.AreEqual(7, ((JsonElement)usage.Contents.Single().RawRepresentation!).GetProperty("prompt_tokens_details").GetProperty("cached_tokens").GetInt32());
    }

    [TestMethod]
    [DataRow("unset")]
    [DataRow("full")]
    [DataRow("none")]
    public async Task ReasoningPreferenceKeepsSemanticOutputSeparateFromTextAndOwnedRawFields(string mode)
    {
        using Context context = new();
        context.Stream.Publish(Initial);
        context.Stream.Publish(Chunk("""{"reasoning_content":"  Think\nabout café 🌍. "}"""));
        const string text = "<think>keep this</think> Answer";
        context.Stream.Publish(Chunk(JsonSerializer.Serialize(new { content = text })));
        context.Stream.Publish(Chunk(finish: "future_finish"));
        context.Stream.Publish("[DONE]");
        ChatOptions options = new()
        {
            Reasoning = new ReasoningOptions
            {
                Output = mode switch
                {
                    "full" => ReasoningOutput.Full, "none" => ReasoningOutput.None, _ => null
                }
            }
        };
        List<ChatResponseUpdate> updates = [];

        ChatResponse response = await RecordAsync(context.Model.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "text")], options), updates)
            .ToChatResponseAsync().WaitAsync(Watchdog);
        context.Dispose();

        Assert.AreEqual(text, response.Text);
        Assert.HasCount(1, response.Messages);
        Assert.HasCount(mode == "none" ? 0 : 1, response.Messages[0].Contents.OfType<TextReasoningContent>().ToArray());
        Assert.AreEqual("future_finish", response.FinishReason?.Value);
        ChatResponseUpdate reasoning = updates.Single(update => update.AdditionalProperties?.ContainsKey("reasoning_content") == true);
        Assert.AreEqual("  Think\nabout café 🌍. ", ((JsonElement)reasoning.AdditionalProperties!["reasoning_content"]!).GetString());
        Assert.AreEqual("  Think\nabout café 🌍. ", ((JsonElement)reasoning.RawRepresentation!).GetProperty("choices")[0].GetProperty("delta").GetProperty("reasoning_content").GetString());
        if (mode != "none")
        {
            Assert.AreEqual("  Think\nabout café 🌍. ", ((JsonElement)reasoning.Contents.Single().RawRepresentation!).GetString());
        }

        Assert.AreEqual(mode == "unset" ? null : "deepseek", context.Payload.TryGetProperty("reasoning_format", out JsonElement format) ? format.GetString() : null);
    }

    private static string Chunk(string delta = "{}", string? finish = null, long created = 1735689600, string? choiceMetadata = null)
        => $$"""
             {"id":"chat-123","model":"server-model","created":{{created}},
              "choices":[{"index":0,"delta":{{delta}},"finish_reason":{{JsonSerializer.Serialize(finish)}}{{(choiceMetadata is null ? "" : "," + choiceMetadata)}}}]}
             """;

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

        public Context(string id = "test-model")
        {
            this.Content = new TrackedContent(this.Stream);
            this.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            this.Respond = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = this.Content });
            this.httpClient = new HttpClient(new TestHttpMessageHandler(async (request, token) =>
            {
                Assert.AreEqual(HttpMethod.Post, request.Method);
                Assert.AreEqual("/api/v1/chat/completions", request.RequestUri!.AbsolutePath);
                Assert.AreEqual("", request.RequestUri.Query);
                Assert.AreEqual("", request.RequestUri.Fragment);
                Assert.AreEqual("Bearer", request.Headers.Authorization?.Scheme);
                Assert.AreEqual("test-key", request.Headers.Authorization?.Parameter);
                Assert.AreEqual("text/event-stream", request.Headers.Accept.Single().MediaType);
                Assert.IsTrue(request.Headers.CacheControl!.NoCache);
                Assert.AreEqual("application/json", request.Content!.Headers.ContentType?.MediaType);
                this.Payload = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
                Interlocked.Increment(ref this.requestCount);
                return await this.Respond(token);
            }));
            this.client = new RestClient(new Uri("http://localhost/api/"), "test-key", this.httpClient);
            this.Model = new ChatCompletionModel(id, this.client, this.lifetime.Token);
            this.Model.InitializeModelProperties(new ModelPropsDto());
        }

        public ChatCompletionModel Model { get; }
        public ControlledEventStream Stream { get; } = new();
        public TrackedContent Content { get; }
        public JsonElement Payload { get; private set; }
        public int RequestCount => Volatile.Read(ref this.requestCount);
        public Func<CancellationToken, Task<HttpResponseMessage>> Respond { get; set; }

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
            this.Content.Dispose();
        }

        public Task AssertGateAvailableAsync()
            => this.Model.RunRequestAsync((_, _, _) => Task.FromResult(1), default).WaitAsync(Watchdog);

        public void CancelLifetime() => this.lifetime.Cancel();
    }
}